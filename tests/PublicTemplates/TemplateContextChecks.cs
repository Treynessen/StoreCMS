using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Controllers;
using Treynessen.SettingsManagement;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Treynessen.Database.Entities;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class TemplateContextChecks
{
    internal static void Run(string root)
    {
        const string ids = "[Page:ID]|[Product:ID]";
        const string gallery = "[Product:Images{skip: 0}{left_side: <i>[Product:ID]:}{right_side: </i>}]";
        const string special = "[Product:IfSpecial]\r\n  [Page:ID]|[Product:ID]\r\n[/Product:IfSpecial]";
        const string stock = "[Product:IfDiscount][Page:ID]|[Product:ID][/Product:IfDiscount]";
        var page = new UsualPage { ID = 4215 };
        var category = new CategoryPage { ID = 5193 };
        var first = new ProductPage { ID = 6913, Alias = "context-test", PageName = "A&", SpecialProduct = true };
        var second = new ProductPage { ID = 7026, Alias = "context-other", PageName = "B", Price = 20, OldPrice = 30 };
        var time = new FixtureClock();
        var environment = new FixtureEnvironment { ContentRootPath = root };
        var request = new PublicTemplateRequest(new DefaultHttpContext(), environment);
        request.HttpContext.Request.Path = "/catalog";
        request.HttpContext.Request.QueryString = new QueryString("?page=1&search=test");
        var listing = request with { Products = [first, second], CurrentPage = 1, PagesCount = 2 };
        var html = PublicTemplateSet.Create([
            KeyValuePair.Create("outer", PublicTemplateParser.Parse("[#inner]")),
            KeyValuePair.Create("inner", PublicTemplateParser.Parse(ids))
        ], PublicTemplateParser.Parse("<b>[#outer]</b>"));
        var feeds = PublicTemplateSet.Create([
            KeyValuePair.Create("outer", PublicTemplateParser.ParseFeed("[#inner]", false)),
            KeyValuePair.Create("inner", PublicTemplateParser.ParseFeed(ids, false))
        ]);
        var feed = new PublicFeedRender(PublicFeedFormat.Xml, [first, second],
            new Dictionary<int, List<ProductPage>> { [category.ID] = [second] });

        string Render(string source, Page? model = null, PublicTemplateRequest? current = null, PublicFeedRender? data = null)
        {
            using var output = new StringWriter(CultureInfo.GetCultureInfo("ru-RU"));
            var template = data is null ? PublicTemplateParser.Parse(source) : PublicTemplateParser.ParseFeed(source, true);
            PublicTemplateRenderer.Render(template, data is null ? html : feeds,
                new PublicTemplateContext(model, "/images/products/", time, HtmlEncoder.Default, current, data), output);
            return output.ToString();
        }

        static void Equal(string label, string expected, string actual)
        {
            if (actual != expected)
                throw new InvalidOperationException($"{label}: {actual.Replace("\n", "\\n")} != {expected.Replace("\n", "\\n")}");
            Console.WriteLine($"PASS {label}");
        }

        static void Contains(string label, string expected, string actual)
        {
            if (!actual.Contains(expected, StringComparison.Ordinal))
                throw new InvalidOperationException($"{label}: {expected} missing from {actual}");
            Console.WriteLine($"PASS {label}");
        }

        Equal("ordinary", "4215|[Product:ID]\n", Render(ids, page, request));
        Equal("category", "5193|[Product:ID]\n", Render(ids, category, listing));
        Equal("product", "6913|6913\n", Render(ids, first, request));
        Equal("nested-chunks", "6913|6913\n", Render("[#outer]", first, request));
        Equal("listing", "5193|<b>6913|6913\n</b>\n<b>7026|7026\n</b>\n", Render("[Page:ID]|[ProductList]", category, listing));
        Equal("search-with-model-free-list", "[Page:ID]|<b>6913|6913\n</b>\n<b>7026|7026\n</b>\n",
            Render("[Page:ID]|[ProductList]", current: listing));
        Equal("empty-list-and-pagination", "|", Render("[ProductList]|[PageButtons]",
            current: listing with { Products = [], PagesCount = 0 }));
        Equal("404-without-model-or-list", $"{ids}|[Page:Title]|[ProductList]|[PageButtons]\n",
            Render($"{ids}|[Page:Title]|[ProductList]|[PageButtons]", current: request));
        Equal("missing-property", "||0\n", Render("[Product:Article]|[Page:Keywords]|[Product:Price]", first, request));

        const string pageFields = "[Page:Title]|[Page:Name]|[Page:Url]|[Page:Breadcrumbs]|[Page:Content]|" +
            "[Page:Description]|[Page:Keywords]|[Page:RobotsIndex]|[Page:RobotsFollow]";
        const string productFields = "[Product:Name]|[Product:Description]|[Product:ShortDescription]|[Product:Article]|" +
            "[Product:Price]|[Product:OldPrice]|[Product:CurrentPrice]|[Product:Price-Formatted]|" +
            "[Product:OldPrice-Formatted]|[Product:CurrentPrice-Formatted]|[Product:Barcode]|[Product:MainImageUrl]";
        Equal("all-page-fields-without-model", pageFields + "\n", Render(pageFields));
        Equal("all-product-fields-on-category", productFields + "\n", Render(productFields, category, listing));
        Equal("missing-chunk-and-clock", "[#Absent Name]|4:5:6/29-12-2026\n",
            Render("[#Absent Name]|[HOUR]:[MINUTE]:[SECOND]/[DAY]-[MONTH]-[YEAR]"));
        Equal("special-true-stock-false", "\r\n  6913|6913\r\n|", Render(special + "|" + stock, first, request));
        Equal("stock-true", "7026|7026", Render(stock, second, request));
        Equal("condition-no-product-preserve-and-continue", $"start\r\n  {special}\r\n  5193\n",
            Render($"start\r\n  {special}\r\n  [Page:ID]", category, listing));
        Equal("counters-in-conditions", "1|2", Render("[Product:IfSpecial][Counter id=2][/Product:IfSpecial]|[Counter id=2]", first, request));
        const string invalid = "[Product:IfStock][Page:ID][/Product:IfStfock]";
        Equal("damaged-case-and-unknown", $"{invalid}|[Product:IfStock]6913|[product:ID]|[Page:unknown]\n",
            Render($"{invalid}|[Product:IfStock][Page:ID]|[product:ID]|[Page:unknown]", first, request));

        string images = Path.Combine(root, "Storage", "images", "products", first.ID.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(images);
        File.WriteAllBytes(Path.Combine(images, "context-test.jpg"), []);
        Equal("gallery-uses-current-product", "<i>6913:/images/products/6913/context-test.jpg</i>", Render(gallery, first, request));
        Equal("gallery-no-images", "|7026\n", Render(gallery + "|[Product:ID]", second, request));
        Equal("gallery-no-product", gallery + "5193\n", Render(gallery + "[Page:ID]", category, listing));
        Equal("gallery-no-request", gallery + "\n", Render(gallery, first));
        Contains("implicit-pagination", "href=\"/catalog?search=test&amp;page=2\"", Render("[PageButtons]", category, listing));
        const string tag = "<PaGe-BuTtOnS current-path='/x' current-page='[Product:ID]' pages-count='2' > ignored </PAGE-BUTTONS >";
        Equal("special-tag-unresolved-attribute", tag + "4215\n", Render(tag + "[Page:ID]", page, request));
        Equal("explicit-pagination-not-needed", "|\n", Render("<page-buttons current-path='/x' current-page='1' pages-count='1' />|", page, request));
        Contains("explicit-pagination-without-list", "href=\"/x?search=test&amp;page=2\"",
            Render("<page-buttons current-path='/x' current-page='1' pages-count='2'></page-buttons>", page, request));
        const string image = "<ImAgE  src = '[Product:MainImageUrl]' max-width='32' >[Page:ID]</ImAgE>";
        Equal("image-unresolved-attribute", image + "4215\n", Render(image + "[Page:ID]", page, request));
        Equal("image-no-request", image + "6913\n", Render(image + "[Page:ID]", first));
        Equal("image-no-source", "<image id=\"6913\">6913</image>\n", Render("<image id='[Page:ID]'>[Product:ID]</image>", first, request));
        const string imageWithCounter = "<image id='[Counter id=2]' src='[Product:MainImageUrl]' />";
        Equal("inapplicable-tag-does-not-increment-counter", imageWithCounter + "|1",
            Render(imageWithCounter + "|[Counter id=2]", page, request));

        Equal("feed-outside-loop", ids + "|" + special, Render(ids + "|" + special, current: request, data: feed));
        Equal("feed-all-and-category", "6913|6913:A&amp;;7026|7026:B;/7026|7026",
            Render("[foreach][#outer]:[Product:Name];[/foreach]/[foreach category_id=5193]" + ids + "[/foreach]", current: request, data: feed));
        Equal("feed-empty-category", "()", Render("([foreach category_id=999]" + ids + "[/foreach])", current: request, data: feed));
        Equal("feed-conditions", "\r\n  6913|6913\r\n7026|7026", Render("[foreach]" + special + stock + "[/foreach]", current: request, data: feed));
        Equal("feed-html-is-format-markup", "<image>[Product:ID]</image>[ProductList][PageButtons]",
            Render("<image>[Product:ID]</image>[ProductList][PageButtons]", current: request, data: feed));
        string loop = "[foreach category_id=5193]\r\n  " + ids + "\r\n[/foreach]";
        Equal("loop-outside-feed", loop + "|4215\n", Render(loop + "|[Page:ID]", page, request));
        Equal("invalid-loop-and-nested-markers", "[foreach category_id=0][Page:ID][/foreach]|[foreach]6913[/foreach][foreach]7026[/foreach]",
            Render("[foreach category_id=0][Page:ID][/foreach]|[foreach][foreach][Page:ID][/foreach][/foreach]", current: request, data: feed));
        var views = PublicTemplateSnapshot.Build(
            [new(1, "check", ids + "|[ProductList]", "~/Views/Templates/check.cshtml")], [],
            ids);
        string config = Path.Combine(root, "routes.json");
        File.WriteAllText(config, """
            {"SearchPageSettings":{"SearchPageTemplateId":1},"PageNotFoundSettings":{"PageNotFoundTemplateId":1}}
            """);
        using var services = new ServiceCollection()
            .AddSingleton<IWebHostEnvironment>(environment)
            .AddSingleton(HtmlEncoder.Default)
            .AddSingleton(new ConfigurationHandler(config))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Features.Set(views);
        var controller = new PageController(null!) { ControllerContext = new ControllerContext { HttpContext = http } };
        page.TemplateId = 1;
        first.TemplateId = 1;
        Equal("ordinary-controller-without-db", "4215|[Product:ID]|[ProductList]\n",
            ((ContentResult)controller.UsualPage(page)).Content!);
        Equal("product-controller-without-db", "6913|6913|[ProductList]\n",
            ((ContentResult)controller.ProductPage(first)).Content!);
        Equal("empty-search-controller-without-db", ids + "|",
            ((ContentResult)controller.SearchPage(new PageControllerModel())).Content!);
        http = new DefaultHttpContext { RequestServices = services };
        http.Features.Set(views);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        Equal("404-controller-without-db", ids + "|[ProductList]\n",
            ((ContentResult)controller.PageNotFound()).Content!);
        Equal("404-status", "404", http.Response.StatusCode.ToString(CultureInfo.InvariantCulture));
    }

    internal static void CompareSite(string backup, string fixtureRoot)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(backup));
        var tables = document.RootElement.GetProperty("payload").GetProperty("tables");
        var products = Rows("ProductPages").Select(row => row.Deserialize<ProductPage>()!)
            .Where(product => product.Published).OrderBy(product => product.ID).ToList();
        var usual = Rows("UsualPages").Select(row => row.Deserialize<UsualPage>()!).ToArray();
        var categories = Rows("CategoryPages").Select(row => row.Deserialize<CategoryPage>()!).ToArray();
        var snapshot = PublicTemplateSnapshot.Build(Sources("Templates"), Sources("Chunks"),
            Rows("ProductBlock").Single().GetProperty("TemplateSource").GetString(),
            Rows("Feeds").Select(row => new PublicFeedSource(Id(row), row.GetProperty("Name").GetString()!,
                row.GetProperty("Extension").GetString()!, row.GetProperty("TemplateSource").GetString()!, "fixture")));
        var environment = new FixtureEnvironment { ContentRootPath = fixtureRoot };
        var request = new PublicTemplateRequest(new DefaultHttpContext(), environment);

        foreach (Page model in usual.Cast<Page>().Concat(categories).Concat(products))
        {
            if (model.TemplateId is not int id || !snapshot.Views.TryGetValue(id, out var template))
                continue;
            request.HttpContext.Request.Path = model.RequestPath;
            var context = model is CategoryPage
                ? Listing(products.Where(product => product.PreviousPageID == model.ID).ToArray())
                : request;
            Print($"{model.GetType().Name}/{model.ID}", template, snapshot.Set, model, context);
        }
        request.HttpContext.Request.Path = "/search";
        Print("search", snapshot.Views[6], snapshot.Set, null, Listing(products));
        Print("empty-search", snapshot.Views[6], snapshot.Set, null, Listing([]));
        request.HttpContext.Request.Path = "/unavailable";
        Print("404", snapshot.Views[4], snapshot.Set, null, request);
        foreach (var feed in snapshot.Feeds.Values.OrderBy(feed => feed.Source.Id))
        {
            var format = feed.Source.Extension is "xml" or "yml" ? PublicFeedFormat.Xml : PublicFeedFormat.Text;
            var data = new PublicFeedRender(format, products, products.GroupBy(product => product.PreviousPageID)
                .ToDictionary(group => group.Key, group => group.ToList()));
            Print($"feed/{feed.Source.Id}", feed.Template, snapshot.FeedSet, null, request, data);
        }

        JsonElement.ArrayEnumerator Rows(string table) => tables.GetProperty(table).GetProperty("rows").EnumerateArray();
        static int Id(JsonElement row) => row.GetProperty("ID").GetInt32();
        IEnumerable<PublicTemplateSource> Sources(string table) => Rows(table).Select(row =>
            new PublicTemplateSource(Id(row), row.GetProperty("Name").GetString()!,
                row.GetProperty("TemplateSource").GetString(), row.GetProperty("TemplatePath").GetString()!));

        PublicTemplateRequest Listing(IReadOnlyCollection<ProductPage> rows) =>
            request with { Products = rows.Take(20).ToArray(), CurrentPage = 1, PagesCount = (rows.Count + 19) / 20 };

        static void Print(string label, ParsedPublicTemplate template, PublicTemplateSet set, Page? model,
            PublicTemplateRequest request, PublicFeedRender? feed = null)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            PublicTemplateRenderer.Render(template, set,
                new PublicTemplateContext(model, "/images/products/", new FixtureClock(), HtmlEncoder.Default, request, feed), output);
            string rendered = output.ToString();
            var markers = new[] { "[Page:", "[Product:", "[ProductList]", "[PageButtons]", "[foreach" };
            int unresolved = markers.Sum(marker => rendered.Split(marker, StringSplitOptions.None).Length - 1);
            var fields = System.Text.RegularExpressions.Regex.Matches(rendered, @"\[(?:Page|Product):[A-Za-z-]+\]")
                .Select(match => match.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            Console.WriteLine($"{label} {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rendered)))} {unresolved} {string.Join(',', fields)}");
        }
    }

    private sealed class FixtureClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 29, 4, 5, 6, TimeSpan.Zero);
    }

    private sealed class FixtureEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
