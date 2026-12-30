using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Treynessen.Database.Entities;
using Treynessen.Extensions;
using Treynessen.TemplatesManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

internal sealed class LegacyRazorBaseline : IAsyncDisposable
{
    private readonly System.IO.DirectoryInfo root = Directory.CreateTempSubdirectory("storecms-stage1-");
    private readonly WebApplication app;

    internal LegacyRazorBaseline()
    {
        WriteView("_ViewImports", "@using Treynessen.Database.Entities\n@using Treynessen.Functions\n" +
            "@using Treynessen.ImagesManagement\n@addTagHelper Treynessen.TagHelpers.ImageTagHelper, StoreCMS\n" +
            "@addTagHelper Treynessen.TagHelpers.PageButtonsTagHelper, StoreCMS\n");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root.FullName });
        builder.Logging.ClearProviders();
#pragma warning disable ASPDEPR003
        builder.Services.AddControllersWithViews().AddRazorRuntimeCompilation();
#pragma warning restore ASPDEPR003
        app = builder.Build();
    }

    internal string ProductImagesUrlPrefix => app.Environment.GetProductsImagesFolderSrc();
    internal IWebHostEnvironment Environment => app.Environment;

    internal PublicTemplateRequest CreateRequest(string path, string query, IReadOnlyList<ProductPage>? products = null,
        int? current = null, int? count = null, string? cssClass = null)
    {
        var http = new DefaultHttpContext { RequestServices = app.Services };
        http.Request.Path = new PathString(path);
        http.Request.QueryString = new QueryString(query);
        return new PublicTemplateRequest(http, app.Environment, products, current, count, cssClass);
    }

    internal Task<string> RenderSource(string name, string? source, Page? model, PublicTemplateRequest? request = null) =>
        RenderView(WriteSource(name, source), model, request);

    internal string WriteSource(string name, string? source)
    {
        string cshtml = TemplatesManagementFunctions.SourceToCSHTML(null, source, "Page", app.Environment, null);
        return WriteView(name, cshtml);
    }

    internal string WriteView(string name, string cshtml)
    {
        string file = Path.Combine(root.FullName, name + ".cshtml");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, cshtml);
        return "/" + name + ".cshtml";
    }

    internal async Task<string> RenderView(string path, Page? model, PublicTemplateRequest? request = null)
    {
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (request is not null)
        {
            http.Request.Path = request.HttpContext.Request.Path;
            http.Request.QueryString = request.HttpContext.Request.QueryString;
            http.Items["products"] = request.Products?.ToList();
            http.Items["CurrentPage"] = request.CurrentPage;
            http.Items["PagesCount"] = request.PagesCount;
            http.Items["PaginationStyleName"] = request.PaginationClass;
        }
        var action = new ActionContext(http, new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<ICompositeViewEngine>();
        var view = engine.GetView(null, path, isMainPage: true);
        if (!view.Success)
            throw new InvalidOperationException($"Не найдено эталонное представление {path}.");

        var metadata = scope.ServiceProvider.GetRequiredService<IModelMetadataProvider>();
        var viewData = new ViewDataDictionary(metadata, action.ModelState) { Model = model };
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var context = new ViewContext(action, view.View, viewData,
            new TempDataDictionary(http, new EmptyTempDataProvider()), writer, new HtmlHelperOptions());
        await view.View.RenderAsync(context);
        return writer.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        // [Комментарий ИИ-агента]: Удаляем только созданный экземпляром временный корень и сгенерированные в нём тестовые изображения.
        root.Delete(recursive: true);
    }

    private sealed class EmptyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
