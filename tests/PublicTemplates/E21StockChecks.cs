using System.Globalization;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Treynessen.AdminPanelTypes;
using Treynessen.Controllers;
using Treynessen.Database;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using Treynessen.Localization;
using Treynessen.PagesManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class E21StockChecks
{
    private const string In = "[Product:IfInStock]в наличии[/Product:IfInStock]";
    private const string Out = "[Product:IfOutOfStock]нет в наличии[/Product:IfOutOfStock]";
    private const string FormField = "PageModel.InStock";
    private static int checks;

    internal static async Task RunAsync()
    {
        await CheckFormsAsync();
        CheckRendering();
        Console.WriteLine($"PASS E21.2A ({checks} проверок)");
    }

    private static async Task CheckFormsAsync()
    {
        var registration = new ServiceCollection();
        registration.AddLogging();
        using var diagnostics = new DiagnosticListener("StockChecks");
        registration.AddSingleton(diagnostics);
        registration.AddSingleton<DiagnosticSource>(diagnostics);
        registration.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        registration.AddSingleton<ICategoriesAndProductsLocalization, RuCategoriesAndProductsLocalization>();
        registration.AddControllersWithViews().AddApplicationPart(typeof(AdminPanelController).Assembly);
        using var services = registration.BuildServiceProvider();
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;

        Equal(true, new ProductPage().InStock, "Значение новой товарной модели");
        using var db = new CMSDatabase(new DbContextOptionsBuilder<CMSDatabase>()
            .UseNpgsql("Host=localhost;Database=metadata_only").Options);
        var property = db.Model.FindEntityType(typeof(ProductPage))!.FindProperty(nameof(ProductPage.InStock))!;
        Equal("boolean", property.GetColumnType(), "Тип SQL");
        Equal(false, property.IsNullable, "NOT NULL");
        Equal(true, property.GetDefaultValue(), "DEFAULT true");
        Equal(true, property.Sentinel, "Sentinel для сохранения явного false");
        Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAdd, property.ValueGenerated, "Значение БД при вставке по умолчанию");

        var rows = new[]
        {
            (Values: new[] { "true", "false" }, Expected: (bool?)true, Prev: false),
            (Values: new[] { "false", "false" }, Expected: (bool?)false, Prev: true),
            (Values: new[] { "false" }, Expected: (bool?)false, Prev: true),
            (Values: Array.Empty<string>(), Expected: (bool?)null, Prev: false),
            (Values: Array.Empty<string>(), Expected: (bool?)null, Prev: true)
        };
        foreach (var (values, expected, previous) in rows)
        {
            var (page, state) = await BindAsync(provider, values);
            Equal(0, state.ErrorCount, "Привязка без ошибок");
            Equal(expected, page.InStock, "Привязка чекбокса");
            var product = new ProductPage { ID = 9, Published = true, SpecialProduct = true, Price = 100, OldPrice = 200 };
            DatabaseInteraction.TrackProductEdit(db, product, page.InStock, previous);
            Equal(expected ?? previous, product.InStock, "Редактирование товара");
            Equal(expected.HasValue, db.Entry(product).Property(row => row.InStock).IsModified, "Включение наличия в UPDATE");
            Equal((true, true, 100u, 200u), (product.Published, product.SpecialProduct, product.Price, product.OldPrice),
                "Независимость свойств");
            db.ChangeTracker.Clear();
        }

        var (_, invalid) = await BindAsync(provider, ["invalid", "false"]);
        Equal(ModelValidationState.Invalid, invalid.GetFieldValidationState(FormField), "Некорректное значение отвергается при привязке");

        await CheckViewAsync(provider, "AddProduct", null, true);
        foreach (bool value in new[] { true, false })
        {
            var model = PagesManagementFunctions.PageToPageModel(new ProductPage { ID = 9, InStock = value });
            Equal<bool?>(value, model.InStock, "Модель редактора");
            await CheckViewAsync(provider, "EditProduct", model, value);
        }
    }

    private static async Task<(PageModel Model, ModelStateDictionary State)> BindAsync(IServiceProvider provider, string[] values)
    {
        var context = new ActionContext(new DefaultHttpContext { RequestServices = provider }, new RouteData(), new ActionDescriptor());
        var metadata = provider.GetRequiredService<IModelMetadataProvider>().GetMetadataForType(typeof(PageModel));
        var factory = provider.GetRequiredService<IModelBinderFactory>();
        var binder = factory.CreateBinder(new ModelBinderFactoryContext { Metadata = metadata, CacheToken = metadata });
        var fields = new Dictionary<string, StringValues> { ["PageModel.Title"] = "Товар" };
        if (values.Length > 0)
            fields.Add(FormField, new StringValues(values));
        var input = new FormValueProvider(BindingSource.Form, new FormCollection(fields), CultureInfo.InvariantCulture);
        var binding = DefaultModelBindingContext.CreateBindingContext(context, input, metadata, null, "PageModel");
        await binder.BindModelAsync(binding);
        return ((PageModel)binding.Result.Model!, context.ModelState);
    }

    private static async Task CheckViewAsync(IServiceProvider provider, string viewName, PageModel? model, bool checkedValue)
    {
        string path = $"/Views/AdminPanel/CategoriesAndProducts/{viewName}.cshtml";
        var item = new RazorCompiledItemLoader().LoadItems(typeof(AdminPanelController).Assembly).Single(x => x.Identifier == path);
        var page = (IRazorPage)Activator.CreateInstance(item.Type)!;
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Items["Templates"] = Array.Empty<Template>();
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        using var writer = new StringWriter();
        var view = new ViewContext(action, new UnusedView(path),
            new ViewDataDictionary<PageModel>(new EmptyModelMetadataProvider(), action.ModelState) { Model = model! },
            new TempDataDictionary(http, provider.GetRequiredService<ITempDataProvider>()), writer, new HtmlHelperOptions());
        page.ViewContext = view;
        provider.GetRequiredService<IRazorPageActivator>().Activate(page, view);
        await page.ExecuteAsync();
        string html = writer.ToString();
        Equal(true, html.Contains("<label for=\"Published\">Опубликован</label>", StringComparison.Ordinal), "Подпись публикации товара");
        var checkbox = Regex.Match(html, """<input[^>]*id="InStock"[^>]*>""");
        Equal(true, checkbox.Success && checkbox.Value.Contains($"name=\"{FormField}\""), "Привязка HTML чекбокса");
        Equal(checkedValue, checkbox.Value.Contains(" checked"), "Начальное состояние HTML");
        Equal(true, checkbox.Value.Contains(checkedValue ? "value=\"true\"" : "value=\"false\""), "Значение при AJAX");
        int fallback = html.IndexOf($"type=\"hidden\" name=\"{FormField}\" value=\"false\"", StringComparison.Ordinal);
        Equal(true, fallback > checkbox.Index && html.IndexOf("id=\"Published\"", StringComparison.Ordinal) < checkbox.Index &&
            html.IndexOf("id=\"SpecialProduct\"", StringComparison.Ordinal) > checkbox.Index, "Порядок полей и резервное значение");
        Equal(true, html.Contains("getElementById('InStock').addEventListener('click', checkboxEventHandler)"),
            "Подключён штатный обработчик переключения");
    }

    private sealed class UnusedView(string path) : IView
    {
        public string Path => path;
        public Task RenderAsync(ViewContext context) => throw new NotSupportedException();
    }

    private static void CheckRendering()
    {
        var available = new ProductPage { Published = false, SpecialProduct = false, Price = 0, OldPrice = 0 };
        var unavailable = new ProductPage { InStock = false, Published = true, SpecialProduct = true, Price = 900, OldPrice = 1000 };
        Equal("в наличии|", Html(In + "|" + Out, available), "Наличие независимо от нулевых цен и публикации");
        Equal("|нет в наличии", Html(In + "|" + Out, unavailable), "Отсутствие при опубликованном спецтоваре со скидкой");
        Equal(In + "|" + Out + "\n", Html(In + "|" + Out, new CategoryPage()), "Неприменимый контекст категории");
        Equal(In + "|" + Out + "\n", Html(In + "|" + Out), "Неприменимый контекст без модели");

        string nested = "[Product:IfDiscount]" + Out + "[/Product:IfDiscount]";
        Equal("нет в наличии", Html(nested, unavailable), "Вложенное условие");
        Equal("", Html(nested, available), "Ложное внешнее условие");
        string malformed = "[Product:IfInStock][Product:Price][/Product:IfOutOfStock]";
        Equal(malformed + "|900\n", Html(malformed + "|[Product:Price]", unavailable), "Повреждённые границы сохранены целиком");
        Equal("[Product:IfOutOfStock]900\n", Html("[Product:IfOutOfStock][Product:Price]", unavailable), "Незакрытый блок");
        Equal("скидка", Html("[Product:IfDiscount]скидка[/Product:IfDiscount]", unavailable), "Скидка не зависит от наличия");

        var htmlChunks = PublicTemplateSet.Create([KeyValuePair.Create("stock", PublicTemplateParser.Parse(In + Out))],
            PublicTemplateParser.Parse("<b>[#stock]</b>"));
        var request = new PublicTemplateRequest(new DefaultHttpContext(), null!) { Products = [available, unavailable] };
        Equal("<b>в наличии</b>\n<b>нет в наличии</b>\n", Html("[ProductList]", new CategoryPage(), htmlChunks, request),
            "Товарный блок и чанк получают модель каждого товара");

        var feed = new PublicFeedRender(PublicFeedFormat.Text, [available, unavailable], new Dictionary<int, List<ProductPage>>());
        var chunks = PublicTemplateSet.Create([KeyValuePair.Create("stock", PublicTemplateParser.ParseFeed(In + Out, false))]);
        var parsed = PublicTemplateParser.ParseFeed(In + "|[foreach][#stock];[/foreach]", true);
        Equal(In + "|в наличии;нет в наличии;", Render(parsed, chunks, null, feed: feed), "Цикл фида и неприменимый корень");
    }

    private static string Html(string source, Page? model = null, PublicTemplateSet? chunks = null, PublicTemplateRequest? request = null) =>
        Render(PublicTemplateParser.Parse(source), chunks ?? PublicTemplateSet.Create([]), model, request);

    private static string Render(ParsedPublicTemplate parsed, PublicTemplateSet chunks, Page? model,
        PublicTemplateRequest? request = null, PublicFeedRender? feed = null)
    {
        using var output = new StringWriter();
        PublicTemplateRenderer.Render(parsed, chunks,
            new PublicTemplateContext(model, "/images/products/", TimeProvider.System, HtmlEncoder.Default, request, feed), output);
        return output.ToString();
    }

    private static void Equal<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{label}: ожидалось {expected}, получено {actual}");
        checks++;
    }
}
