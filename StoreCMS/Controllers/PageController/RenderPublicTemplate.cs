using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Database.Entities;
using Treynessen.Extensions;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Controllers;

public partial class PageController
{
    private PublicTemplateSnapshot PublicSnapshot => HttpContext.Features.Get<PublicTemplateSnapshot>()
        ?? throw new InvalidOperationException("Снимок публичных шаблонов не закреплён за запросом.");

    private ParsedPublicTemplate FindPublicTemplate(int? templateId) =>
        templateId is int id && PublicSnapshot.Views.TryGetValue(id, out var template) ? template : null;

    private ContentResult RenderPublicTemplate(ParsedPublicTemplate template, Page page = null)
    {
        var http = HttpContext;
        var env = http.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var request = new PublicTemplateRequest(http, env, http.Items["products"] as IReadOnlyList<ProductPage>,
            http.Items["CurrentPage"] as int?, http.Items["PagesCount"] as int?, http.Items["PaginationStyleName"] as string);
        using var output = new StringWriter();
        PublicTemplateRenderer.Render(template, PublicSnapshot.Set,
            new PublicTemplateContext(page, env.GetProductsImagesFolderSrc(), TimeProvider.System,
                http.RequestServices.GetRequiredService<HtmlEncoder>(), request), output, http.RequestAborted);
        return Content(output.ToString(), "text/html; charset=utf-8");
    }
}
