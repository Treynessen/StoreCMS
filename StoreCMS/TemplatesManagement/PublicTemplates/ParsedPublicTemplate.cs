#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Treynessen.Database.Entities;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal sealed record ParsedPublicTemplate(
    string Source, ImmutableArray<PublicTemplateNode> Nodes, ImmutableArray<PublicChunkNode> ChunkReferences,
    bool UsesProductList, PublicFeedSelection? FeedSelection = null);

internal abstract record PublicTemplateNode;

internal sealed record PublicLiteralNode(int Offset, int Length, int AfterBlock, int BeforeBlock) : PublicTemplateNode;

internal abstract record PublicContextNode(int Offset, int Length) : PublicTemplateNode;

internal sealed record PublicFieldNode(PublicTemplateField Field, PublicFieldScope Scope, int Offset, int Length)
    : PublicContextNode(Offset, Length);

internal enum PublicFieldScope { Any, Page, Product }

internal sealed record PublicConditionNode(
    PublicTemplateCondition Condition, ImmutableArray<PublicTemplateNode> Body, int Offset, int Length)
    : PublicContextNode(Offset, Length);

internal sealed record PublicFeedSelection(bool AllProducts, ImmutableHashSet<int> CategoryIds);

internal sealed record PublicForeachNode(int? CategoryId, ImmutableArray<PublicTemplateNode> Body, int Offset, int Length)
    : PublicContextNode(Offset, Length);

internal sealed record PublicInactiveNode(int Offset, int Length) : PublicContextNode(Offset, Length);

internal sealed record PublicCounterNode(int Id) : PublicTemplateNode;

internal sealed record PublicChunkNode(string Name, int Offset, int Length) : PublicTemplateNode;

internal sealed record PublicGalleryNode(int Skip, string Source, ImmutableArray<PublicTemplateNode> Body,
    int Offset, int Length) : PublicContextNode(Offset, Length);

internal sealed record PublicGalleryUrlNode : PublicTemplateNode;

internal sealed record PublicProductListNode(int Offset, int Length) : PublicContextNode(Offset, Length);

internal sealed record PublicPageButtonsNode(int Offset, int Length) : PublicContextNode(Offset, Length);

internal enum PublicTagKind { Image, PageButtons }

internal sealed record PublicTagNode(PublicTagKind Kind, ImmutableArray<PublicTagAttribute> Attributes,
    ImmutableArray<PublicTemplateNode> Body, bool SelfClosing, int Offset, int Length)
    : PublicContextNode(Offset, Length);

internal sealed record PublicTagAttribute(string Name, ImmutableArray<PublicTemplateNode> Value, int Offset);

internal enum PublicTemplateCondition { Special, Discount, NotSpecial, NoDiscount, InStock, OutOfStock, Published, Unpublished }

internal sealed record PublicTemplateContext(
    Page? Model, string ProductImagesUrlPrefix, TimeProvider Clock, HtmlEncoder Encoder,
    PublicTemplateRequest? Request = null, PublicFeedRender? Feed = null)
{
    internal ProductPage? Product => Model as ProductPage;
}

internal sealed record PublicTemplateRequest(HttpContext HttpContext, IWebHostEnvironment Environment,
    IReadOnlyList<ProductPage>? Products = null, int? CurrentPage = null, int? PagesCount = null,
    string? PaginationClass = null);

internal enum PublicFeedFormat { Text, Xml }

internal sealed record PublicFeedRender(PublicFeedFormat Format, IReadOnlyList<ProductPage> AllProducts,
    IReadOnlyDictionary<int, List<ProductPage>> Categories);

internal class PublicTemplateException(string message, int? offset = null) : FormatException(message)
{
    internal int? Offset { get; } = offset;
}

internal sealed class PublicTemplateLimitException(string message) : PublicTemplateException(message);
