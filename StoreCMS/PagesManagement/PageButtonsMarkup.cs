#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;

namespace Treynessen.PagesManagement;

internal readonly record struct PageButtonsData(string? Path, string Query, int? Current, int? Count)
{
    internal bool HasButtons => !string.IsNullOrEmpty(Path) && Current is > 0 && Count is > 1 && Current <= Count;
}

internal static class PageButtonsMarkup
{
    internal static void WriteLinks(TextWriter writer, HtmlEncoder encoder, PageButtonsData data)
    {
        if (!data.HasButtons)
            return;

        int current = data.Current!.Value;
        int count = data.Count!.Value;
        string query = WithoutPage(data.Query);
        string first = data.Path + query;
        string pagePrefix = first + (query.Length == 0 ? "?page=" : "&page=");

        long start = Math.Max(1L, (long)current - 2);
        long end = Math.Min((long)count, (long)current + 2);
        if (start >= 2)
            WriteLink(writer, encoder, first, "«");

        for (long page = start; page <= end; page++)
        {
            string label = page.ToString(CultureInfo.InvariantCulture);
            if (page == current)
            {
                writer.Write("<li><span>");
                writer.Write(label);
                writer.Write("</span></li>");
            }
            else
                WriteLink(writer, encoder, pagePrefix + label, label);
        }

        if (end < count)
            WriteLink(writer, encoder, pagePrefix + count.ToString(CultureInfo.InvariantCulture), "»");
    }

    private static void WriteLink(TextWriter writer, HtmlEncoder encoder, string url, string label)
    {
        writer.Write("<li><a href=\"");
        encoder.Encode(writer, url);
        writer.Write("\">");
        writer.Write(label);
        writer.Write("</a></li>");
    }

    private static string WithoutPage(string query)
    {
        if (string.IsNullOrEmpty(query))
            return string.Empty;

        var parameters = new List<string>();
        string value = query[0] == '?' ? query[1..] : query;
        foreach (string part in value.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            string name = equals < 0 ? part : part[..equals];
            if (!string.Equals(Uri.UnescapeDataString(name), "page", StringComparison.OrdinalIgnoreCase))
                parameters.Add(part);
        }
        return parameters.Count == 0 ? string.Empty : "?" + string.Join('&', parameters);
    }
}
