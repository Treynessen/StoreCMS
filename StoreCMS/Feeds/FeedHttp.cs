#nullable enable

using System;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Database.Context;
using Treynessen.SettingsManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Feeds;

internal sealed class FeedHttp(RequestDelegate next)
{
    internal static bool IsRequest(HttpContext context)
    {
        if (AdminPanelAddress.IsFeedPath(context.Request.Path.Value)) return true;
        if (RawPath(context) is not { } raw) return false;
        var decoded = new PathString(Uri.UnescapeDataString(raw));
        return decoded.StartsWithSegments(context.Request.PathBase, out var remaining) &&
            AdminPanelAddress.IsFeedPath(remaining.Value);
    }

    private static string? RawPath(HttpContext context)
    {
        string? target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(target)) return null;
        int start = 0;
        if (!target.StartsWith('/'))
        {
            int schemeEnd = target.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return null;
            start = target.IndexOf('/', schemeEnd + 3);
            if (start < 0) return null;
        }

        int query = target.IndexOf('?');
        if (query >= 0 && query < start) return null;
        return query < 0 ? target[start..] : target[start..query];
    }

    public async Task InvokeAsync(HttpContext context, FeedStorage storage, HtmlEncoder encoder)
    {
        string? path = context.Request.Path.Value;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!TryFileKey(context, path, out var key))
        {
            await next(context);
            return;
        }

        var snapshot = context.Features.Get<PublicTemplateSnapshot>()!;
        if (!snapshot.Feeds.TryGetValue(key, out var feed))
        {
            await next(context);
            return;
        }

        var (mediaType, format) = key.Item2 switch
        {
            "xml" => ("application/xml", PublicFeedFormat.Xml),
            "yml" => ("application/xml", PublicFeedFormat.Xml),
            "yaml" => ("application/yaml", PublicFeedFormat.Text),
            "csv" => ("text/csv", PublicFeedFormat.Text),
            "json" => ("application/json", PublicFeedFormat.Text),
            _ => ("text/plain", PublicFeedFormat.Text)
        };

        var database = context.RequestServices.GetRequiredService<CMSDatabase>();
        await using var content = await storage.OpenAsync(feed, snapshot.FeedSet, database, context, encoder, format);
        if (content is null)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentType = mediaType + "; charset=utf-8";
        response.ContentLength = content.Length;
        await content.CopyToAsync(response.Body, context.RequestAborted);
    }

    private static bool TryFileKey(HttpContext context, string? path, out (string, string) key)
    {
        key = default;
        const string prefix = "/feeds/";
        if (path?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true) return false;
        if (RawPath(context) is { } raw)
        {
            string decoded = Uri.UnescapeDataString(raw);
            // [Комментарий ИИ-агента]: Не допускаем нормализацию пути или повторное декодирование знака процента.
            if (decoded != context.Request.PathBase.Value + path ||
                decoded.AsSpan().Count('%') != Regex.Count(raw, "%25"))
                return false;
        }

        string file = path[prefix.Length..];
        int dot = file.IndexOf('.');
        if (dot <= 0) return false;
        string name = file[..dot].ToLowerInvariant();
        string? extension = FeedNames.NormalizeExtension(file[(dot + 1)..]);
        if (!FeedNames.IsFileName(name, extension)) return false;
        key = (name, extension!);
        return true;
    }
}
