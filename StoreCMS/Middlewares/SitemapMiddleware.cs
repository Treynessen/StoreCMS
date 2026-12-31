using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;
using Treynessen.Database.Context;

namespace Treynessen.Middlewares
{
    public class SitemapMiddleware
    {
        private const string Namespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
        private readonly RequestDelegate next;

        public SitemapMiddleware(RequestDelegate next)
        {
            this.next = next;
        }

        public async Task InvokeAsync(HttpContext context, CMSDatabase db)
        {
            var request = context.Request;
            if (!request.Path.Equals("/sitemap.xml", StringComparison.Ordinal))
            {
                await next(context);
                return;
            }

            var paths = await db.UsualPages.Where(page => page.Published && page.IsIndex).Select(page => page.RequestPath)
                .Concat(db.CategoryPages.Where(page => page.Published && page.IsIndex).Select(page => page.RequestPath))
                .Concat(db.ProductPages.Where(page => page.Published && page.IsIndex).Select(page => page.RequestPath))
                .ToArrayAsync(context.RequestAborted);

            var urls = paths.Select(path => UriHelper.BuildAbsolute(request.Scheme, request.Host, request.PathBase, new PathString(path)))
                .Distinct(StringComparer.Ordinal);

            using var content = new MemoryStream();
            using (var xml = XmlWriter.Create(content, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
            {
                xml.WriteStartDocument();
                xml.WriteStartElement("urlset", Namespace);
                foreach (var url in urls)
                {
                    xml.WriteStartElement("url", Namespace);
                    xml.WriteElementString("loc", Namespace, url);
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }

            context.Response.ContentType = "application/xml; charset=utf-8";
            content.Position = 0;
            await content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }
}
