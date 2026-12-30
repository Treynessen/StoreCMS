#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Treynessen.Database.Entities;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal sealed record PublicTemplateField(Func<PublicTemplateContext, string?> Read, bool Encode = false);

internal static class PublicTemplateFields
{
    private static readonly NumberFormatInfo GroupedPriceFormat = NumberFormatInfo.ReadOnly(new NumberFormatInfo
    {
        NumberGroupSeparator = "\u202F",
        NumberGroupSizes = [3]
    });

    private static readonly Dictionary<string, PublicTemplateField> Fields = new(StringComparer.Ordinal)
    {
        ["Page:ID"] = new(context => context.Model?.ID.ToString(CultureInfo.InvariantCulture)),
        ["Page:Title"] = new(context => context.Model?.Title),
        ["Page:Name"] = new(context => context.Model?.PageName),
        ["Page:Url"] = new(context => context.Model?.RequestPath),
        ["Page:Breadcrumbs"] = new(context => context.Model?.BreadcrumbsHtml),
        ["Page:Content"] = new(context => context.Model?.Content),
        ["Page:Description"] = new(context => context.Model?.PageDescription),
        ["Page:Keywords"] = new(context => context.Model?.PageKeywords),
        ["Page:RobotsIndex"] = new(context => context.Model is { } page ? (page.IsIndex ? "index" : "noindex") : null),
        ["Page:RobotsFollow"] = new(context => context.Model is { } page ? (page.IsFollow ? "follow" : "nofollow") : null),
        ["Product:ID"] = new(context => context.Product?.ID.ToString(CultureInfo.InvariantCulture)),
        ["Product:Name"] = new(context => context.Product?.PageName),
        ["Product:ShortDescription"] = new(context => context.Product?.ShortDescription),
        ["Product:Price"] = new(context => context.Product?.Price.ToString(CultureInfo.InvariantCulture)),
        ["Product:OldPrice"] = new(context => context.Product?.OldPrice.ToString(CultureInfo.InvariantCulture)),
        ["Product:Price-Formatted"] = new(context => context.Product?.Price.ToString("N0", GroupedPriceFormat)),
        ["Product:OldPrice-Formatted"] = new(context => context.Product?.OldPrice.ToString("N0", GroupedPriceFormat)),
        ["Product:Price-Span"] = new(context => Span(context.Product?.Price.ToString(CultureInfo.InvariantCulture))),
        ["Product:OldPrice-Span"] = new(context => Span(context.Product?.OldPrice.ToString(CultureInfo.InvariantCulture))),
        ["Product:Price-Formatted-Span"] = new(context => Span(context.Product?.Price.ToString("N0", GroupedPriceFormat))),
        ["Product:OldPrice-Formatted-Span"] = new(context => Span(context.Product?.OldPrice.ToString("N0", GroupedPriceFormat))),
        ["Product:PricePair-Span"] = new(context => PricePair(context.Product, RawPrice)),
        ["Product:PricePair-Formatted-Span"] = new(context => PricePair(context.Product, GroupedPrice)),
        ["Product:Barcode"] = new(context => context.Product?.Barcode),
        ["Product:Article"] = new(context => context.Product?.Article, Encode: true),
        ["Product:Description"] = new(context => context.Product?.Content),
        ["Product:MainImageUrl"] = new(context => context.Product is { } product
            ? $"{context.ProductImagesUrlPrefix}{product.ID}/{product.Alias}.jpg" : null, Encode: true),
        ["HOUR"] = new(context => context.Clock.GetLocalNow().Hour.ToString()),
        ["MINUTE"] = new(context => context.Clock.GetLocalNow().Minute.ToString()),
        ["SECOND"] = new(context => context.Clock.GetLocalNow().Second.ToString()),
        ["DAY"] = new(context => context.Clock.GetLocalNow().Day.ToString()),
        ["MONTH"] = new(context => context.Clock.GetLocalNow().Month.ToString()),
        ["YEAR"] = new(context => context.Clock.GetLocalNow().Year.ToString())
    };

    internal static PublicTemplateField? Find(string name) => Fields.GetValueOrDefault(name);

    private static string RawPrice(uint price) => price.ToString(CultureInfo.InvariantCulture);

    private static string GroupedPrice(uint price) => price.ToString("N0", GroupedPriceFormat);

    private static string? Span(string? value) => value is null ? null : $"<span>{value}</span>";

    private static string? PricePair(ProductPage? product, Func<uint, string> format)
    {
        if (product is null)
            return null;

        string? current = Span(format(product.Price));
        return product.OldPrice == 0 ? current : current + Span(format(product.OldPrice));
    }
}
