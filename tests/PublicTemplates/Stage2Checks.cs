using System.Globalization;
using System.Net;
using System.Runtime.Loader;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Treynessen.Database.Entities;
using Treynessen.Extensions;
using Treynessen.LogManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class Stage2Checks
{
    private static readonly PublicTemplateSet NoChunks = PublicTemplateSet.Create([]);

    internal static async Task RunAsync(LegacyRazorBaseline legacy, string? priorBinaryPath)
    {
        var first = new ProductPage { ID = 101, Alias = "photo", PageName = "Alpha", Title = "title & \"quote\"", Barcode = "8", SpecialProduct = true };
        var second = new ProductPage { ID = 102, Alias = "single", PageName = "Beta", Barcode = "не число" };
        var third = new ProductPage { ID = 103, Alias = "none", PageName = "Gamma", Barcode = "8" };
        string firstPath = SaveImages(legacy, first, "photo.jpg", "photo_10.jpg", "photo_2.jpg", "other.jpg");
        SaveImages(legacy, second, "single.jpg");

        await Galleries(legacy, first, second, third);
        await Images(legacy, first, firstPath);
        await Pagination(legacy, first);
        await ProductList(legacy, first, second, third);
        if (priorBinaryPath is not null)
            ComparePriorTagHelpers(legacy, first, priorBinaryPath);
    }

    private static async Task Galleries(LegacyRazorBaseline legacy, ProductPage first, ProductPage second, ProductPage third)
    {
        var request = legacy.CreateRequest("/catalog", "");
        foreach (var (name, product, skip, names) in new (string, ProductPage, int, string[])[]
        {
            ("all", first, 0, ["photo.jpg", "photo_2.jpg", "photo_10.jpg"]),
            ("skip", first, 1, ["photo_2.jpg", "photo_10.jpg"]),
            ("one", second, 0, ["single.jpg"]),
            ("none", third, 0, []),
            ("skip_all", first, 4, [])
        })
        {
            string source = $"[Product:Images{{skip: {skip}}}{{left_side: <img alt=\"\" src=\"}}{{right_side: \">}}]";
            string expected = string.Concat(names.Select(file => $"<img alt=\"\" src=\"/images/products/{product.ID}/{file}\">"));
            Equal(expected, await legacy.RenderSource("gallery_" + name, source, product, request), "Прежняя галерея " + name);
            Equal(expected, Render(legacy, source, product, request), "Новая галерея " + name);
        }

        const string multi = "[Product:Images{skip: 2}{left_side: (}{right_side: )}]|" +
            "[Product:Images{skip: 0}{left_side: <b>}{right_side: </b>}]";
        Equal("(/images/products/101/photo_10.jpg)|<b>/images/products/101/photo.jpg</b>" +
                "<b>/images/products/101/photo_2.jpg</b><b>/images/products/101/photo_10.jpg</b>",
            Render(legacy, multi, first, request), "Две галереи на одной строке");
        string gallerySource = multi[..multi.IndexOf('|')];
        Equal(gallerySource + "\n", Render(legacy, gallerySource, new UsualPage(), request), "Галерея вне модели товара");

        const string composed = "[Product:Images{skip: 1}{left_side: [Product:IfSpecial([Page:Name])][Counter id=2]<image src=\"}" +
            "{right_side: \" max-width=\"8\" alt=\"[Page:Title]\"></image>}]";
        string combined = Render(legacy, composed, first, request);
        Require(combined.StartsWith("Alpha1<img", StringComparison.Ordinal) && combined.Contains("Alpha2<img", StringComparison.Ordinal) &&
            combined.Contains("photo_2_8x6.jpg?v=", StringComparison.Ordinal) && combined.Contains("photo_10_8x6.jpg?v=", StringComparison.Ordinal) &&
            combined.Contains("alt=\"title &amp; &quot;quote&quot;\"", StringComparison.Ordinal), "Условия, счётчик, тег и HTML-кодирование в галерее");
        Console.WriteLine("PASS: 5 эталонов Razor для галереи, пустая модель, несколько галерей и вложенные конструкции.");
    }

    private static async Task Images(LegacyRazorBaseline legacy, ProductPage product, string folder)
    {
        var request = legacy.CreateRequest("/catalog", "");
        foreach (var (name, source, expectedPart) in new (string, string, string)[]
        {
            ("native", "<image src=\"[Product:MainImageUrl]\" alt=\"[Page:Title]\" class=\"card\" style=\"display:block\"></image>",
                "photo.jpg?v="),
            ("exact", "<image src=\"[Product:MainImageUrl]\" width=\"9\" height=\"7\" quality=\"60\"></image>",
                "photo_9x7_q60.jpg?v="),
            ("max", "<image src=\"[Product:MainImageUrl]\" max-height=\"6\" max-width=\"8\" data-id=\"alpha\" />",
                "photo_8x6.jpg?v="),
            ("full", "<image src=\"/missing.jpg\" full-path=\"" + Path.Combine(folder, "photo_2.jpg") + "\"></image>", "photo_2.jpg?v="),
            ("missing", "<image src=\"/images/products/101/missing.jpg\"></image>", ""),
            ("condition", "[Product:IfSpecial(<image src=\"[Product:MainImageUrl]\" max-width=\"8\"></image>)]", "photo_8x6.jpg?v=")
        })
        {
            string before = await legacy.RenderSource("image_" + name, source, product, request);
            string after = Render(legacy, source, product, request);
            if (name == "condition")
                Equal(" " + after + " ", before, "Razor добавляет пробелы вокруг тега в условии");
            else
                Equal(before, after, "Эквивалентность изображения " + name);
            Require(expectedPart.Length == 0 ? !after.Contains('<') : after.Contains(expectedPart, StringComparison.Ordinal),
                "Результат обработки изображения " + name);
        }
        const string literalTags = "<div title='<image src=\"nowhere\" />'>[Page:Name]</div>" +
            "<!-- <image src=\"nowhere\" /> --><script>const text = '<page-buttons>';</script>";
        Equal(literalTags.Replace("[Page:Name]", "Alpha", StringComparison.Ordinal) + "\n",
            Render(legacy, literalTags, product, request), "Теги внутри атрибута, комментария и скрипта остаются литералами");
        Console.WriteLine("PASS: 6 сравнений <image> с Razor, размеры, качество, пустой результат и full-path.");
    }

    private static async Task Pagination(LegacyRazorBaseline legacy, ProductPage product)
    {
        const string query = "?q=a%2Bb&filter=a&filter=b&flag&page=4";
        foreach (var (page, targets) in new (int, int[])[] { (1, [2, 3, 8]), (4, [0, 2, 3, 5, 6, 8]), (8, [0, 6, 7]) })
        {
            var request = legacy.CreateRequest("/catalog", query, [], page, 8, "catalog-pages");
            const string source = "[PageButtons]";
            string expected = await legacy.RenderSource("pagination_" + page, "[ProductList]" + source, product, request);
            string actual = Render(legacy, source, product, request);
            Equal(expected, " " + actual + " ", "Страница " + page + " с пробелами Razor вокруг тега");
            Require(actual.Contains($"<li><span>{page}</span></li>", StringComparison.Ordinal), "Активная страница " + page);
            string[] urls = Regex.Matches(actual, "href=\"([^\"]+)\"").Select(match => WebUtility.HtmlDecode(match.Groups[1].Value)).ToArray();
            string[] expectedUrls = targets.Select(target => "/catalog?q=a%2Bb&filter=a&filter=b&flag" + (target == 0 ? string.Empty : "&page=" + target)).ToArray();
            Require(urls.SequenceEqual(expectedUrls), "Сохранены порядок параметров и ссылки страницы " + page);
        }

        const string explicitTag = "<page-buttons current-path=\"/catalog\" current-page=\"4\" pages-count=\"8\" style=\"color:red\"></page-buttons>";
        var edgeRequest = legacy.CreateRequest("/ignored", "?homepage=3&page=&%70age=4&next=%2Fx");
        string explicitHtml = Render(legacy, explicitTag, null, edgeRequest);
        Equal(await legacy.RenderSource("pagination_tag", explicitTag, null, edgeRequest), explicitHtml, "Явный тег пагинации");
        Require(explicitHtml.Contains("<ul style=\"color:red\">", StringComparison.Ordinal) &&
            explicitHtml.Contains("/catalog?homepage=3&amp;next=%2Fx", StringComparison.Ordinal) &&
            !explicitHtml.Contains("%70age", StringComparison.Ordinal), "Не удаляются похожие ключи и убирается только page");
        string single = Render(legacy, "[PageButtons]", null, legacy.CreateRequest("/catalog", "", [], 1, 1));
        Equal(string.Empty, single, "Единственная страница без навигации");
        Equal("[PageButtons]\n", Render(legacy, "[PageButtons]", null, edgeRequest), "Нет контекста списка для пагинации");
        Console.WriteLine("PASS: 4 сравнения пагинации с Razor, граничные страницы и точное сохранение query.");
    }

    private static async Task ProductList(LegacyRazorBaseline legacy, ProductPage first, ProductPage second, ProductPage third)
    {
        var request = legacy.CreateRequest("/catalog", "", [third, first, second]);
        const string card = "<article>[Product:Name] [Counter id=1][#badge]|[Counter id=1]</article>";
        const string badge = "<b>[Page:Name] [Counter id=1]</b>";
        legacy.WriteSource("badge", badge);
        legacy.WriteView("Settings/product_block", "@model Page\n@{ int counter = 0; }<article>@Html.Raw(Model.PageName) " +
            "@(++counter)@{ Write(await Html.PartialAsync(\"/badge.cshtml\", Model, null)); }|@(++counter)</article>\n");

        var chunks = new[] { KeyValuePair.Create("badge", PublicTemplateParser.Parse(badge)) };
        var templates = PublicTemplateSet.Create(chunks, PublicTemplateParser.Parse(card));
        string expected = await legacy.RenderSource("list", "[ProductList]", null, request);
        string actual = Render(legacy, "[ProductList]", null, request, templates);
        Equal(expected, actual, "Товарный блок с вложенным чанком и отдельными счётчиками");
        Require(actual.StartsWith("<article>Gamma 1<b>Gamma 1</b>", StringComparison.Ordinal) &&
            actual.Contains("<article>Alpha 1<b>Alpha 1</b>", StringComparison.Ordinal) &&
            actual.EndsWith("<article>Beta 1<b>Beta 1</b>\n|2</article>\n", StringComparison.Ordinal), "Порядок товаров и локальное состояние карточки");
        Equal(string.Empty, Render(legacy, "[ProductList]", null, request with { Products = [] }, templates), "Пустой список");

        var partialFailures = new RequestLogScope();
        using var logs = new FailureLog();
        using var services = new ServiceCollection().AddLogging(builder => builder.AddProvider(logs)).BuildServiceProvider();
        var retryRequest = request with { Products = [second, second, second, second, first] };
        retryRequest.HttpContext.Features.Set(partialFailures);
        retryRequest.HttpContext.RequestServices = services;
        var failing = PublicTemplateSet.Create([], PublicTemplateParser.Parse("<em>[Product:Name]</em>" +
            "<image src=\"[Product:MainImageUrl]\" max-width=\"[Product:Barcode]\"></image>"));
        string recovered = Render(legacy, "[ProductList]", null, retryRequest, failing);
        Require(recovered.StartsWith("<em>Alpha</em><img", StringComparison.Ordinal) && !recovered.Contains("Beta", StringComparison.Ordinal),
            "Неудачные карточки не оставляют частичный HTML, следующие карточки выводятся");
        Equal(4, partialFailures.PartialFailures, "Ошибки отдельных карточек переданы действующему ограничителю диагностики");
        Equal(3, logs.Events.Count, "Лимит записей диагностики карточек на запрос");
        Require(logs.Events.All(item => item.Code == TechnicalCode.ProductBlockRenderFailed && item.ObjectId is null),
            "Код диагностики и отсутствие идентификатора карточки соответствуют действующей политике");
        var chunkFailure = new RequestLogScope();
        var requestWithChunk = request with { Products = [second] };
        requestWithChunk.HttpContext.Features.Set(chunkFailure);
        requestWithChunk.HttpContext.RequestServices = services;
        var failingChunk = PublicTemplateSet.Create(
            [KeyValuePair.Create("bad", PublicTemplateParser.Parse("<em>отбросить</em><image src=\"[Product:MainImageUrl]\" max-width=\"[Product:Barcode]\"></image>"))],
            PublicTemplateParser.Parse("<article>[#bad][Product:Name]</article>"));
        Equal("<article>Beta</article>\n", Render(legacy, "[ProductList]", null, requestWithChunk, failingChunk),
            "Отказ дочернего чанка сохраняет остальную карточку");
        Equal(1, chunkFailure.PartialFailures, "Отказ дочернего чанка регистрируется один раз");
        Equal(TechnicalCode.ChunkRenderFailed, logs.Events[^1].Code, "Отдельный код диагностики чанка");

        var noBlock = legacy.CreateRequest("/catalog", "", [first]);
        noBlock.HttpContext.RequestServices = services;
        Equal(string.Empty, Render(legacy, "[ProductList]", null, noBlock), "Отсутствующий товарный блок подавляется");
        Equal(TechnicalCode.ProductBlockRenderFailed, logs.Events[^1].Code, "Отсутствующий блок диагностируется");
        var cancelled = legacy.CreateRequest("/catalog", "", [first]);
        cancelled.HttpContext.RequestAborted = new CancellationToken(true);
        Expect<OperationCanceledException>(() => Render(legacy, "[ProductList]", null, cancelled, templates), "Отмена не подавляется как ошибка карточки");

        Expect<PublicTemplateException>(() => PublicTemplateSet.Create([], PublicTemplateParser.Parse("[ProductList]")), "Прямая рекурсия списка");
        Expect<PublicTemplateException>(() => PublicTemplateSet.Create(
            [KeyValuePair.Create("loop", PublicTemplateParser.Parse("[Product:IfSpecial][ProductList][/Product:IfSpecial]"))],
            PublicTemplateParser.Parse("[#loop]")), "Косвенная рекурсия списка через чанк и условие");
        Console.WriteLine("PASS: эталон списка с вложенным чанком, порядок, счётчики, пустой список, диагностика, отмена и рекурсия.");
    }

    private static string SaveImages(LegacyRazorBaseline legacy, ProductPage product, params string[] names)
    {
        string folder = Path.Combine(legacy.Environment.GetProductsImagesFolderFullPath(), product.ID.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        using var bitmap = new SKBitmap(16, 12);
        bitmap.Erase(SKColors.Coral);
        using var image = SKImage.FromBitmap(bitmap);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        foreach (string name in names)
        {
            using var stream = File.Create(Path.Combine(folder, name));
            jpeg.SaveTo(stream);
        }
        return folder;
    }

    private static void ComparePriorTagHelpers(LegacyRazorBaseline legacy, ProductPage product, string path)
    {
        var isolated = new AssemblyLoadContext("StoreCMS-prior-tag-helpers", isCollectible: true);
        try
        {
            var oldAssembly = isolated.LoadFromAssemblyPath(Path.GetFullPath(path));
            Require(oldAssembly.GetType("Treynessen.ImagesManagement.ImagePresentation") is null,
                "Сравнение требует StoreCMS.dll, собранную до выделения общих операций этапа 2");
            var imageType = oldAssembly.GetType("Treynessen.TagHelpers.ImageTagHelper", throwOnError: true)!;
            var image = (TagHelper)Activator.CreateInstance(imageType, legacy.Environment, null)!;
            imageType.GetProperty("Src")!.SetValue(image, "/images/products/101/photo.jpg");
            imageType.GetProperty("Width")!.SetValue(image, 9);
            imageType.GetProperty("Height")!.SetValue(image, 7);
            imageType.GetProperty("Quality")!.SetValue(image, 60);
            string oldImage = RunPriorTag(image, "image");
            string newImage = Render(legacy, "<image src=\"[Product:MainImageUrl]\" width=\"9\" height=\"7\" quality=\"60\"></image>",
                product, legacy.CreateRequest("/catalog", ""));
            Equal(oldImage + "\n", newImage, "Параметры и разметка изображения из исходной сборки");

            var paginationType = oldAssembly.GetType("Treynessen.TagHelpers.PageButtonsTagHelper", throwOnError: true)!;
            var pagination = (TagHelper)Activator.CreateInstance(paginationType)!;
            paginationType.GetProperty("CurrentPath")!.SetValue(pagination, "/catalog");
            paginationType.GetProperty("CurrentPage")!.SetValue(pagination, 4);
            paginationType.GetProperty("PagesCount")!.SetValue(pagination, 8);
            paginationType.GetProperty("Class")!.SetValue(pagination, "catalog-pages");
            string tag = "<page-buttons current-path=\"/catalog\" current-page=\"4\" pages-count=\"8\" class=\"catalog-pages\"></page-buttons>";
            var normal = legacy.CreateRequest("/catalog", "?filter=alpha&page=4&order=asc");
            var context = new ViewContext { HttpContext = normal.HttpContext };
            paginationType.GetProperty("Context")!.SetValue(pagination, context);
            string oldPagination = RunPriorTag(pagination, "page-buttons");
            string newPagination = Render(legacy, tag, null, normal);
            Equal(oldPagination.Replace("&", "&amp;", StringComparison.Ordinal) + "\n", newPagination,
                "Порядок, ссылки и HTML прежней пагинации с кодированием разделителей");

            var edge = legacy.CreateRequest("/catalog", "?homepage=3&page=4&next=%2Fx");
            context.HttpContext = edge.HttpContext;
            Require(!RunPriorTag(pagination, "page-buttons").Contains("homepage=3", StringComparison.Ordinal) &&
                Render(legacy, tag, null, edge).Contains("homepage=3", StringComparison.Ordinal), "Подтверждённое исправление удаления параметров старой пагинации");
            Console.WriteLine("PASS: исходная StoreCMS.dll до этапа 2 подтверждает вывод изображения, разметку и ссылки пагинации и дефект homepage.");
        }
        finally
        {
            isolated.Unload();
        }
    }

    private static string RunPriorTag(TagHelper helper, string name)
    {
        var input = new TagHelperContext(new TagHelperAttributeList(), new Dictionary<object, object>(), "legacy");
        var output = new TagHelperOutput(name, new TagHelperAttributeList(), (_, _) =>
            Task.FromResult<TagHelperContent>(new DefaultTagHelperContent())) { TagMode = TagMode.StartTagAndEndTag };
        helper.Process(input, output);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        output.WriteTo(writer, HtmlEncoder.Default);
        return writer.ToString();
    }

    private static string Render(LegacyRazorBaseline legacy, string source, Page? model, PublicTemplateRequest request,
        PublicTemplateSet? templates = null)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        PublicTemplateRenderer.Render(PublicTemplateParser.Parse(PublicTemplateParser.ConvertLegacyConditions(source)), templates ?? NoChunks,
            new PublicTemplateContext(model, legacy.ProductImagesUrlPrefix, TimeProvider.System, HtmlEncoder.Default, request), output);
        return output.ToString();
    }

    private static void Equal<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{label}. Razor/эталон {JsonSerializer.Serialize(expected)}, получено {JsonSerializer.Serialize(actual)}.");
    }

    private static void Require(bool expected, string label)
    {
        if (!expected)
            throw new InvalidOperationException(label);
    }

    private static void Expect<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(label);
    }

    private sealed class FailureLog : ILoggerProvider, ILogger
    {
        internal List<TechnicalEvent> Events { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (state is TechnicalEvent item)
                Events.Add(item);
        }
    }
}
