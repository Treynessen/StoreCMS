#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Treynessen.Database.Entities;
using Treynessen.ImagesManagement;
using Treynessen.LogManagement;
using Treynessen.PagesManagement;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal static class PublicTemplateRenderer
{
    private const int MaxRenderDepth = PublicTemplateParser.MaxConditionDepth + PublicTemplateSet.MaxChunkDepth;
    private const int MaxExecutedNodes = 100_000;

    internal static void Render(ParsedPublicTemplate template, PublicTemplateSet templates,
        PublicTemplateContext context, TextWriter output, CancellationToken cancellationToken = default)
    {
        new RenderSession(templates, cancellationToken).WriteTemplate(template, new RenderFrame(context, output), 0);
    }

    private readonly record struct RenderFrame(PublicTemplateContext Context, TextWriter Output,
        string? GalleryUrl = null, bool InProductBlock = false, bool InAttribute = false,
        Action? MarkInapplicable = null, Dictionary<int, int>? OuterCounters = null);

    private readonly record struct RenderedAttribute(string Name, string? Value, int Offset);

    private sealed class FeedIterationWriter(TextWriter output) : TextWriter(output.FormatProvider)
    {
        private StringBuilder? leadingWhitespace;
        private bool hasContent;

        public override Encoding Encoding => output.Encoding;

        internal void BeginIteration()
        {
            leadingWhitespace = null;
            hasContent = false;
        }

        public override void Write(char value) => Write([value]);

        public override void Write(string? value) => Write(value.AsSpan());

        public override void Write(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
                return;

            if (!hasContent)
            {
                // [Комментарий ИИ-агента]: Храним только начальные пробелы, пока неизвестно, будет ли у итерации содержимое.
                if (value.IsWhiteSpace())
                {
                    (leadingWhitespace ??= new StringBuilder()).Append(value);
                    return;
                }

                if (leadingWhitespace is not null)
                {
                    output.Write(leadingWhitespace);
                    leadingWhitespace = null;
                }
                hasContent = true;
            }

            output.Write(value);
        }
    }

    private sealed class RenderSession(PublicTemplateSet templates, CancellationToken cancellationToken)
    {
        private int remainingNodes = MaxExecutedNodes;

        internal void WriteTemplate(ParsedPublicTemplate template, RenderFrame frame, int depth)
        {
            CheckCancellation(frame);
            Dictionary<int, int>? counters = null;
            WriteNodes(template.Source, template.Nodes, frame with { OuterCounters = null }, ref counters, depth);
        }

        private void WriteNodes(string source, ImmutableArray<PublicTemplateNode> nodes, RenderFrame frame,
            ref Dictionary<int, int>? counters, int depth)
        {
            if (depth > MaxRenderDepth)
                throw new PublicTemplateLimitException("Превышена допустимая вложенность при выводе шаблона.");

            for (int index = 0; index < nodes.Length; index++)
            {
                CheckCancellation(frame);
                if (remainingNodes-- == 0)
                    throw new PublicTemplateLimitException("Превышено допустимое число операций вывода шаблона.");

                var node = nodes[index];
                if (node is PublicContextNode contextual && !IsApplicable(contextual, frame.Context))
                {
                    WriteOriginal(source, contextual, frame);
                    continue;
                }

                switch (node)
                {
                    case PublicLiteralNode literal:
                        WriteLiteral(source, nodes, index, literal, frame);
                        break;
                    case PublicFieldNode field:
                        WriteValue(frame, field.Field.Read(frame.Context), field.Field.Encode);
                        break;
                    case PublicConditionNode condition:
                        if (Matches(condition.Condition, frame.Context))
                            WriteNodes(source, condition.Body, frame, ref counters, depth + 1);
                        break;
                    case PublicForeachNode loop:
                        WriteForeach(source, loop, frame, ref counters, depth);
                        break;
                    case PublicCounterNode counter:
                        counters ??= new Dictionary<int, int>();
                        if (!counters.TryGetValue(counter.Id, out int value) && frame.OuterCounters is { } outer)
                            outer.TryGetValue(counter.Id, out value);
                        value++;
                        counters[counter.Id] = value;
                        frame.Output.Write(value);
                        break;
                    case PublicChunkNode chunk:
                        if (templates.FindChunk(chunk.Name) is { } target)
                            WritePartial(target, frame, depth + 1, productBlock: false);
                        else
                            frame.Output.Write(source.AsSpan(chunk.Offset, chunk.Length));
                        break;
                    case PublicGalleryNode gallery:
                        WriteGallery(gallery, frame, ref counters, depth);
                        break;
                    case PublicGalleryUrlNode:
                        WriteValue(frame, frame.GalleryUrl, encode: true);
                        break;
                    case PublicProductListNode:
                        WriteProductList(frame, depth);
                        break;
                    case PublicPageButtonsNode:
                        WriteRequestPageButtons(frame);
                        break;
                    case PublicTagNode tag:
                        WriteTag(tag, source, frame, ref counters, depth);
                        break;
                    default:
                        throw new InvalidOperationException("Неизвестный тип узла публичного шаблона.");
                }
            }
        }

        private void WriteLiteral(string source, ImmutableArray<PublicTemplateNode> nodes, int index,
            PublicLiteralNode literal, RenderFrame frame)
        {
            int start = 0;
            int length = literal.Length;
            if (frame.Context.Feed is null && literal.AfterBlock > 0 && index > 0 && IsBlock(nodes[index - 1], frame.Context))
            {
                start = literal.AfterBlock;
                length -= start;
            }
            if (frame.Context.Feed is null && literal.BeforeBlock > 0 && index + 1 < nodes.Length && IsBlock(nodes[index + 1], frame.Context))
                length -= literal.BeforeBlock;

            var value = source.AsSpan(literal.Offset + start, length);
            if (frame.InAttribute && value.Contains('&'))
                frame.Output.Write(WebUtility.HtmlDecode(value.ToString()));
            else
                frame.Output.Write(value);
        }

        private bool IsBlock(PublicTemplateNode node, PublicTemplateContext context) => node switch
        {
            PublicConditionNode or PublicGalleryNode or PublicProductListNode or PublicPageButtonsNode =>
                IsApplicable((PublicContextNode)node, context),
            PublicCounterNode => true,
            PublicChunkNode chunk => templates.FindChunk(chunk.Name) is not null,
            _ => false
        };

        private static bool IsApplicable(PublicContextNode node, PublicTemplateContext context) => node switch
        {
            PublicFieldNode { Scope: PublicFieldScope.Page } => context.Model is not null,
            PublicFieldNode { Scope: PublicFieldScope.Product } or PublicConditionNode => context.Product is not null,
            PublicGalleryNode => context.Product is not null && context.Request is not null,
            PublicProductListNode or PublicPageButtonsNode => context.Feed is null && context.Request?.Products is not null,
            PublicTagNode { Kind: PublicTagKind.Image } => context.Request is not null && context.Feed is null,
            PublicForeachNode => context.Feed is not null,
            PublicInactiveNode => false,
            _ => true
        };

        private static void WriteOriginal(string source, PublicContextNode node, RenderFrame frame)
        {
            frame.MarkInapplicable?.Invoke();
            var value = source.AsSpan(node.Offset, node.Length);
            int image = frame.GalleryUrl is null ? -1 : value.IndexOf('\0');
            if (image < 0)
                frame.Output.Write(value);
            else
            {
                frame.Output.Write(value[..image]);
                WriteValue(frame, frame.GalleryUrl, encode: true);
                frame.Output.Write(value[(image + 1)..]);
            }
        }

        private static bool Matches(PublicTemplateCondition condition, PublicTemplateContext context)
        {
            var product = context.Product!;
            bool discount = product is { Price: > 0, OldPrice: > 0 };
            return condition switch
            {
                PublicTemplateCondition.Special => product.SpecialProduct,
                PublicTemplateCondition.NotSpecial => !product.SpecialProduct,
                PublicTemplateCondition.Discount => discount,
                PublicTemplateCondition.NoDiscount => !discount,
                PublicTemplateCondition.InStock => product.InStock,
                PublicTemplateCondition.OutOfStock => !product.InStock,
                PublicTemplateCondition.Published => product.Published,
                PublicTemplateCondition.Unpublished => !product.Published,
                _ => throw new InvalidOperationException("Неизвестное условие публичного шаблона.")
            };
        }

        private static void WriteValue(RenderFrame frame, string? value, bool encode)
        {
            if (value is null)
                return;

            if (frame.Context.Feed is { } feed)
                WriteFeedValue(frame.Output, value, feed.Format);
            else if (encode && !frame.InAttribute)
                frame.Context.Encoder.Encode(frame.Output, value);
            else
                frame.Output.Write(value);
        }

        private static void WriteFeedValue(TextWriter output, string value, PublicFeedFormat format)
        {
            if (format == PublicFeedFormat.Text)
            {
                output.Write(value);
                return;
            }

            int start = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char character = value[i];
                string? escaped = character switch
                {
                    '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&apos;",
                    '\t' => "&#9;", '\n' => "&#10;", '\r' => "&#13;",
                    _ => null
                };
                if (escaped is null) continue;
                output.Write(value.AsSpan(start, i - start));
                output.Write(escaped);
                start = i + 1;
            }
            output.Write(value.AsSpan(start));
        }

        private void WriteForeach(string source, PublicForeachNode loop, RenderFrame frame,
            ref Dictionary<int, int>? counters, int depth)
        {
            var feed = frame.Context.Feed!;
            IReadOnlyList<ProductPage>? rows = loop.CategoryId is int category
                ? feed.Categories.GetValueOrDefault(category) : feed.AllProducts;
            if (rows is null) return;

            using var output = new FeedIterationWriter(frame.Output);
            foreach (var product in rows)
            {
                CheckCancellation(frame);
                if (remainingNodes-- == 0)
                    throw new PublicTemplateLimitException("Превышено допустимое число операций вывода шаблона.");
                output.BeginIteration();
                WriteNodes(source, loop.Body, frame with { Context = frame.Context with { Model = product }, Output = output },
                    ref counters, depth + 1);
            }
        }

        private void WriteGallery(PublicGalleryNode gallery, RenderFrame frame, ref Dictionary<int, int>? counters, int depth)
        {
            var product = frame.Context.Product!;
            var request = frame.Context.Request!;
            foreach (string url in ImagesManagementFunctions.GetProductImageUrls(product, request.Environment, gallery.Skip))
                WriteNodes(gallery.Source, gallery.Body, frame with { GalleryUrl = url }, ref counters, depth + 1);
        }

        private void WriteProductList(RenderFrame frame, int depth)
        {
            if (frame.Context.Request?.Products is not { Count: > 0 } products)
                return;
            if (frame.InProductBlock)
                throw new PublicTemplateLimitException("Товарный блок не может повторно выводить список товаров.");

            foreach (var product in products)
            {
                CheckCancellation(frame);
                WritePartial(templates.ProductBlock, frame with
                {
                    Context = frame.Context with { Model = product }, InProductBlock = true
                }, depth + 1, productBlock: true);
            }
        }

        private void WritePartial(ParsedPublicTemplate? template, RenderFrame frame, int depth, bool productBlock)
        {
            if (frame.Context.Feed is not null || frame.Context.Request is not { } request)
            {
                WriteTemplate(template!, frame, depth);
                return;
            }

            using var buffer = new StringWriter(frame.Output.FormatProvider);
            try
            {
                var partial = template ?? throw new PublicTemplateException("Товарный блок не задан.");
                WriteTemplate(partial, frame with { Output = buffer }, depth);
            }
            catch (Exception error) when (error is not PublicTemplateLimitException &&
                !(error is OperationCanceledException && (cancellationToken.IsCancellationRequested ||
                    RazorDiagnostics.IsRequestCancellation(request.HttpContext, error))))
            {
                if (productBlock)
                    RazorDiagnostics.ProductBlockFailed(request.HttpContext, error);
                else
                    RazorDiagnostics.ChunkFailed(request.HttpContext, error);
                return;
            }

            frame.Output.Write(buffer.GetStringBuilder());
        }

        private static void WriteRequestPageButtons(RenderFrame frame)
        {
            if (frame.Context.Request is not { Products: not null } request)
                return;

            var httpRequest = request.HttpContext.Request;
            WritePageButtons(frame, new PageButtonsData(httpRequest.Path.ToString(), httpRequest.QueryString.ToString(),
                request.CurrentPage, request.PagesCount), request.PaginationClass, null, [], false);
        }

        private void WriteTag(PublicTagNode tag, string source, RenderFrame frame,
            ref Dictionary<int, int>? counters, int depth)
        {
            var attributes = new List<RenderedAttribute>(tag.Attributes.Length);
            bool inapplicable = false;
            Dictionary<int, int>? attributeCounters = null;
            foreach (var attribute in tag.Attributes)
            {
                string? value = null;
                if (!attribute.Value.IsDefault)
                {
                    using var writer = new StringWriter(frame.Output.FormatProvider);
                    WriteNodes(source, attribute.Value, frame with
                    {
                        Output = writer, InAttribute = true, MarkInapplicable = () => inapplicable = true,
                        OuterCounters = counters
                    }, ref attributeCounters, depth + 1);
                    if (inapplicable)
                    {
                        WriteOriginal(source, tag, frame);
                        return;
                    }
                    value = writer.ToString();
                }
                attributes.Add(new RenderedAttribute(attribute.Name, value, attribute.Offset));
            }

            if (attributeCounters is not null)
            {
                counters ??= new Dictionary<int, int>();
                foreach (var (id, value) in attributeCounters)
                    counters[id] = value;
            }

            string? cssClass = TakeAttribute(attributes, "class").Value;
            string? style = TakeAttribute(attributes, "style").Value;
            if (tag.Kind == PublicTagKind.PageButtons)
            {
                string? path = TakeAttribute(attributes, "current-path").Value;
                int? current = ReadInteger(TakeAttribute(attributes, "current-page"));
                int? count = ReadInteger(TakeAttribute(attributes, "pages-count"));
                string query = frame.Context.Request?.HttpContext.Request.QueryString.ToString() ?? string.Empty;
                WritePageButtons(frame, new PageButtonsData(path, query, current, count), cssClass, style, attributes, tag.SelfClosing);
                return;
            }

            var settings = new ImagePresentationSettings(TakeAttribute(attributes, "src").Value,
                TakeAttribute(attributes, "full-path").Value, ReadInteger(TakeAttribute(attributes, "width")),
                ReadInteger(TakeAttribute(attributes, "height")), ReadInteger(TakeAttribute(attributes, "max-width")),
                ReadInteger(TakeAttribute(attributes, "max-height")), ReadInteger(TakeAttribute(attributes, "quality")));
            string? alt = TakeAttribute(attributes, "alt").Value;
            string tagName = "image";
            if (settings.HasSource)
            {
                var request = frame.Context.Request!;
                string? resolved = ImagePresentation.ResolveSource(settings, request.Environment,
                    TechnicalLog.For(request.HttpContext, "StoreCMS.PublicTemplates"));
                if (resolved is null)
                    return;

                tagName = "img";
                attributes.Add(new RenderedAttribute("src", resolved, 0));
                AddAttribute(attributes, "alt", alt);
                AddAttribute(attributes, "style", style);
                AddAttribute(attributes, "class", cssClass);
            }

            WriteOpenTag(frame, tagName, attributes, tag.SelfClosing);
            if (!tag.SelfClosing)
            {
                WriteNodes(source, tag.Body, frame, ref counters, depth + 1);
                WriteCloseTag(frame.Output, tagName);
            }
        }

        private static void WritePageButtons(RenderFrame frame, PageButtonsData data, string? cssClass, string? style,
            List<RenderedAttribute> attributes, bool selfClosing)
        {
            if (!data.HasButtons)
                return;

            if (!string.IsNullOrEmpty(cssClass))
                AddAttribute(attributes, "class", cssClass);
            else
                AddAttribute(attributes, "style", style);
            WriteOpenTag(frame, "ul", attributes, selfClosing);
            if (!selfClosing)
            {
                PageButtonsMarkup.WriteLinks(frame.Output, frame.Context.Encoder, data);
                WriteCloseTag(frame.Output, "ul");
            }
        }

        private static RenderedAttribute TakeAttribute(List<RenderedAttribute> attributes, string name)
        {
            int index = attributes.FindIndex(attribute => string.Equals(attribute.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return new RenderedAttribute(name, null, 0);
            var result = attributes[index];
            attributes.RemoveAt(index);
            return result;
        }

        private static int? ReadInteger(RenderedAttribute attribute)
        {
            if (string.IsNullOrEmpty(attribute.Value))
                return null;
            if (int.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            throw new PublicTemplateException($"Атрибут «{attribute.Name}» должен быть целым числом.", attribute.Offset);
        }

        private static void AddAttribute(List<RenderedAttribute> attributes, string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                attributes.Add(new RenderedAttribute(name, value, 0));
        }

        private static void WriteOpenTag(RenderFrame frame, string name, IEnumerable<RenderedAttribute> attributes, bool selfClosing)
        {
            var output = frame.Output;
            output.Write('<');
            output.Write(name);
            foreach (var attribute in attributes)
            {
                output.Write(' ');
                output.Write(attribute.Name);
                if (attribute.Value is not { } value)
                    continue;
                output.Write("=\"");
                frame.Context.Encoder.Encode(output, value);
                output.Write('"');
            }
            output.Write(selfClosing ? " />" : ">");
        }

        private static void WriteCloseTag(TextWriter output, string name)
        {
            output.Write("</");
            output.Write(name);
            output.Write('>');
        }

        private void CheckCancellation(RenderFrame frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            frame.Context.Request?.HttpContext.RequestAborted.ThrowIfCancellationRequested();
        }
    }
}
