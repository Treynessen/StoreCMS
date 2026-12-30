#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal static class PublicTemplateParser
{
    internal const int MaxConditionDepth = 64;
    private const string SpecialStart = "[Product:IfSpecial";
    private const string StockStart = "[Product:IfStock";
    private const string SpecialEnd = "[/Product:IfSpecial]";
    private const string StockEnd = "[/Product:IfStock]";
    private const string LegacyEnd = ")]";

    private static readonly (string Opening, string Closing, PublicTemplateCondition Condition, bool AllowLegacy)[] Conditions =
    [
        (SpecialStart, SpecialEnd, PublicTemplateCondition.Special, true),
        (StockStart, StockEnd, PublicTemplateCondition.Discount, true),
        ("[Product:IfNotSpecial", "[/Product:IfNotSpecial]", PublicTemplateCondition.NotSpecial, false),
        ("[Product:IfDiscount", "[/Product:IfDiscount]", PublicTemplateCondition.Discount, false),
        ("[Product:IfNoDiscount", "[/Product:IfNoDiscount]", PublicTemplateCondition.NoDiscount, false),
        ("[Product:IfInStock", "[/Product:IfInStock]", PublicTemplateCondition.InStock, false),
        ("[Product:IfOutOfStock", "[/Product:IfOutOfStock]", PublicTemplateCondition.OutOfStock, false),
        ("[Product:IfPublished", "[/Product:IfPublished]", PublicTemplateCondition.Published, false),
        ("[Product:IfUnpublished", "[/Product:IfUnpublished]", PublicTemplateCondition.Unpublished, false)
    ];

    // [Комментарий ИИ-агента]: Учитываем завершающий LF прежнего генератора до разбора пробелов вокруг блоков.
    internal static ParsedPublicTemplate Parse(string? source) =>
        new Parser(string.IsNullOrEmpty(source) ? string.Empty : source + '\n', new Dependencies()).Parse();

    internal static ParsedPublicTemplate ParseFeed(string source, bool allowLoops) =>
        new Parser(source, new Dependencies(), textMode: true, allowLoops: allowLoops).Parse();

    internal static string? ConvertLegacyConditions(string? source)
    {
        if (source is null || (!source.Contains(SpecialStart + "(", StringComparison.Ordinal) &&
            !source.Contains(StockStart + "(", StringComparison.Ordinal)))
            return source;

        return Rewrite(source, isFeed: false, upgradeToE21: false);
    }

    internal static string? ConvertToE21(string? source, bool isFeed = false)
    {
        if (source is null || (!source.Contains("[Product:CurrentPrice", StringComparison.Ordinal) &&
            !source.Contains(StockStart, StringComparison.Ordinal) &&
            !source.Contains(SpecialStart + "(", StringComparison.Ordinal)))
            return source;

        return Rewrite(source, isFeed, upgradeToE21: true);
    }

    private static string Rewrite(string source, bool isFeed, bool upgradeToE21)
    {
        var changes = new List<(int Offset, int Length, string Text)>();
        new Parser(isFeed ? source : source + '\n', new Dependencies(),
            replaceBoundary: (offset, length, text) => changes.Add((offset, length, text)),
            textMode: isFeed, allowLoops: isFeed, upgradeToE21: upgradeToE21).Parse();
        if (changes.Count == 0)
            return source;
        var result = new StringBuilder(source.Length);
        int start = 0;
        foreach (var (offset, length, text) in changes)
        {
            result.Append(source, start, offset - start).Append(text);
            start = offset + length;
        }
        return result.Append(source, start, source.Length - start).ToString();
    }

    private sealed class Dependencies
    {
        internal readonly ImmutableArray<PublicChunkNode>.Builder Chunks = ImmutableArray.CreateBuilder<PublicChunkNode>();
        internal bool UsesProductList;
        internal bool AllProducts;
        internal readonly ImmutableHashSet<int>.Builder Categories = ImmutableHashSet.CreateBuilder<int>();
    }

    private readonly record struct ConditionSpan(int End, int BodyStart = 0, int? BodyEnd = null,
        PublicTemplateCondition Condition = default, bool Legacy = false);

    private sealed class OpenCondition(int start, int bodyStart, string? closing, PublicTemplateCondition condition, bool legacy, bool unknown)
    {
        internal int Start { get; } = start;
        internal int BodyStart { get; } = bodyStart;
        internal string? Closing { get; } = closing;
        internal PublicTemplateCondition Condition { get; } = condition;
        internal bool Legacy { get; } = legacy;
        internal bool Unknown { get; } = unknown;
    }

    private readonly record struct LoopSpan(int BodyStart, int BodyEnd, int End, int? CategoryId);

    private sealed class Parser(string source, Dependencies dependencies, int galleryUrlOffset = -1,
        Action<int, int, string>? replaceBoundary = null, bool textMode = false, bool allowLoops = false,
        bool upgradeToE21 = false)
    {
        private int limit = source.Length;
        private int position;
        private Dictionary<int, ConditionSpan>? conditions;
        private Dictionary<int, LoopSpan>? loops;

        private ReadOnlySpan<char> Remaining => source.AsSpan(position, limit - position);

        internal ParsedPublicTemplate Parse()
        {
            var nodes = ReadNodes(0, allowTags: !textMode);
            return new(source, nodes, dependencies.Chunks.ToImmutable(), dependencies.UsesProductList,
                dependencies.AllProducts || dependencies.Categories.Count != 0
                    ? new PublicFeedSelection(dependencies.AllProducts, dependencies.Categories.ToImmutable())
                    : null);
        }

        private ImmutableArray<PublicTemplateNode> ReadNodes(int depth, int? openingOffset = null,
            string? closingTag = null, bool allowTags = true, int? bodyEnd = null, bool inLoop = false)
        {
            conditions ??= IndexConditions(allowTags);
            loops ??= IndexLoops();
            int scopeEnd = bodyEnd ?? limit;
            var nodes = ImmutableArray.CreateBuilder<PublicTemplateNode>();
            int literalStart = position;
            int literalMarkupEnd = position;

            while (position < scopeEnd)
            {
                if (closingTag is not null && position >= literalMarkupEnd && StartsTag("</" + closingTag))
                {
                    AddLiteral(nodes, literalStart, position, depth);
                    ReadEndTag(closingTag);
                    return nodes.ToImmutable();
                }

                if (allowTags && position >= literalMarkupEnd && source[position] == '<')
                    literalMarkupEnd = FindLiteralMarkupEnd();

                int nodeStart = position;
                if (!inLoop && loops?.TryGetValue(position, out var loop) == true && loop.End <= scopeEnd)
                {
                    AddLiteral(nodes, literalStart, nodeStart, depth);
                    if (!allowLoops)
                    {
                        nodes.Add(new PublicInactiveNode(nodeStart, loop.End - nodeStart));
                        position = loop.End;
                        literalStart = position;
                        continue;
                    }
                    EnsureDepth(depth);
                    if (loop.CategoryId is int category)
                        dependencies.Categories.Add(category);
                    else
                        dependencies.AllProducts = true;
                    position = loop.BodyStart;
                    if (position < loop.BodyEnd)
                    {
                        var bodyStart = source.AsSpan(position, loop.BodyEnd - position);
                        if (bodyStart.StartsWith("\r\n", StringComparison.Ordinal))
                            position += 2;
                        else if (bodyStart[0] == '\n')
                            position++;
                    }
                    var body = ReadNodes(depth + 1, allowTags: false, bodyEnd: loop.BodyEnd, inLoop: true);
                    nodes.Add(new PublicForeachNode(loop.CategoryId, body, nodeStart, loop.End - nodeStart));
                    position = loop.End;
                    literalStart = position;
                    continue;
                }

                if (conditions.TryGetValue(position, out var span))
                {
                    AddLiteral(nodes, literalStart, nodeStart, depth);
                    bool rewriting = replaceBoundary is not null;
                    if (span.BodyEnd.HasValue && span.End <= scopeEnd &&
                        (!span.Legacy || rewriting && !textMode) &&
                        (rewriting || !StartsCondition(StockStart)))
                        nodes.Add(ReadCondition(span, depth, allowTags && position >= literalMarkupEnd, inLoop));
                    else
                        AddUnprocessedCondition(nodes, span.End <= scopeEnd ? span.End : Math.Min(scopeEnd, ConditionTokenEnd()));
                    literalStart = position;
                    continue;
                }
                var node = ReadNode(depth, allowTags && position >= literalMarkupEnd);
                if (node is null)
                {
                    position++;
                    continue;
                }

                AddLiteral(nodes, literalStart, nodeStart, depth);
                nodes.Add(node);
                literalStart = position;
            }

            if (openingOffset.HasValue)
                throw new PublicTemplateException($"Тег <{closingTag}> не закрыт.", openingOffset);

            AddLiteral(nodes, literalStart, position, depth);
            return nodes.ToImmutable();
        }

        private PublicTemplateNode? ReadNode(int depth, bool allowTags)
        {
            if (position == galleryUrlOffset)
            {
                position++;
                return new PublicGalleryUrlNode();
            }

            if (allowTags && source[position] == '<')
            {
                if (StartsTag("<image"))
                    return ReadTag(PublicTagKind.Image, "image", depth);
                if (StartsTag("<page-buttons"))
                    return ReadTag(PublicTagKind.PageButtons, "page-buttons", depth);
            }

            if (source[position] != '[')
                return null;

            const string counter = "[Counter id=";

            if (StartsWith("[Product:Images{"))
            {
                if (!textMode)
                    return ReadGallery(depth, allowTags);

                int offset = position;
                try { return ReadGallery(depth, allowTags); }
                catch (PublicTemplateException error) when (error is not PublicTemplateLimitException)
                {
                    position = offset;
                }
            }
            if (!textMode && StartsWith("[ProductList]"))
            {
                int offset = position;
                position += "[ProductList]".Length;
                dependencies.UsesProductList = true;
                return new PublicProductListNode(offset, position - offset);
            }
            if (!textMode && StartsWith("[PageButtons]"))
            {
                int offset = position;
                position += "[PageButtons]".Length;
                return new PublicPageButtonsNode(offset, position - offset);
            }

            int end = FindBracketEnd();
            if (StartsWith(counter))
                return ReadCounter(end, counter.Length);
            if (end < 0)
                return null;

            int start = position;
            if (StartsWith("[#") && end > start + 2)
            {
                var chunk = new PublicChunkNode(source[(start + 2)..end], start, end - start + 1);
                dependencies.Chunks.Add(chunk);
                position = end + 1;
                return chunk;
            }

            string name = source[(start + 1)..end];
            if (upgradeToE21)
            {
                string? replacement = name switch
                {
                    "Product:CurrentPrice" => "Product:PricePair-Span",
                    "Product:CurrentPrice-Formatted" => "Product:PricePair-Formatted-Span",
                    _ => null
                };
                if (replacement is not null)
                {
                    replaceBoundary!(start, end - start + 1, $"[{replacement}]");
                    name = replacement;
                }
            }
            var field = PublicTemplateFields.Find(name);
            if (field is null)
                return null;

            position = end + 1;
            var scope = name.StartsWith("Page:", StringComparison.Ordinal) ? PublicFieldScope.Page :
                name.StartsWith("Product:", StringComparison.Ordinal) ? PublicFieldScope.Product : PublicFieldScope.Any;
            return new PublicFieldNode(field, scope, start, position - start);
        }

        private PublicConditionNode ReadCondition(ConditionSpan span, int depth, bool allowTags, bool inLoop)
        {
            EnsureDepth(depth);
            int start = position;
            bool renameStock = upgradeToE21 && StartsCondition(StockStart);
            if (renameStock)
                replaceBoundary!(position, span.BodyStart - position, "[Product:IfDiscount]");
            else if (span.Legacy)
                replaceBoundary!(position, span.BodyStart - position,
                    (span.Condition == PublicTemplateCondition.Special ? SpecialStart : StockStart) + "]");
            position = span.BodyStart;
            var body = ReadNodes(depth + 1, allowTags: allowTags, bodyEnd: span.BodyEnd, inLoop: inLoop);
            if (renameStock)
                replaceBoundary!(position, span.End - position, "[/Product:IfDiscount]");
            else if (span.Legacy)
                replaceBoundary!(position, LegacyEnd.Length,
                    span.Condition == PublicTemplateCondition.Special ? SpecialEnd : StockEnd);
            position = span.End;
            return new PublicConditionNode(span.Condition, body, start, position - start);
        }

        private void AddUnprocessedCondition(ImmutableArray<PublicTemplateNode>.Builder nodes, int end)
        {
            if (position <= galleryUrlOffset && galleryUrlOffset < end)
            {
                if (position < galleryUrlOffset)
                    nodes.Add(new PublicLiteralNode(position, galleryUrlOffset - position, 0, 0));
                nodes.Add(new PublicGalleryUrlNode());
                position = galleryUrlOffset + 1;
            }
            if (position < end)
                nodes.Add(new PublicLiteralNode(position, end - position, 0, 0));
            position = end;
        }

        private Dictionary<int, ConditionSpan> IndexConditions(bool allowTags)
        {
            var result = new Dictionary<int, ConditionSpan>();
            if (!Remaining.Contains("[Product:If", StringComparison.Ordinal))
                return result;
            var stack = new List<OpenCondition>();
            var imageScopes = new Stack<int>();
            (int Start, int Floor, List<string> Closers)? crossing = null;
            int start = position;
            int markupEnd = position;
            int galleryWithoutEnd = position;
            while (position < limit)
            {
                if (allowTags && position >= markupEnd && source[position] == '<')
                {
                    if (StartsTag("<image") || StartsTag("<page-buttons"))
                    {
                        crossing = null;
                        bool image = StartsTag("<image");
                        int end = FindMarkupTagEnd(position + 1);
                        if (source[end - 1] == '>' && source[end - 2] != '/')
                        {
                            if (image)
                            {
                                EnsureDepth(imageScopes.Count);
                                imageScopes.Push(stack.Count);
                            }
                            else
                            {
                                int closing = source.IndexOf("</page-buttons", end, limit - end, StringComparison.OrdinalIgnoreCase);
                                end = closing < 0 ? limit : FindMarkupTagEnd(closing + 2);
                            }
                        }
                        position = end;
                        continue;
                    }
                    if (imageScopes.Count > 0 && StartsTag("</image"))
                    {
                        crossing = null;
                        FinishOpen(imageScopes.Pop());
                        position = FindMarkupTagEnd(position + 2);
                        continue;
                    }
                    markupEnd = FindLiteralMarkupEnd();
                }

                if (position >= galleryWithoutEnd && StartsWith("[Product:Images{"))
                {
                    var line = Remaining;
                    int lineEnd = line.IndexOfAny('\r', '\n');
                    if (lineEnd >= 0)
                        line = line[..lineEnd];
                    int end = line.IndexOf("}]", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        position += end + 2;
                        continue;
                    }
                    galleryWithoutEnd = position + line.Length;
                }

                int floor = imageScopes.Count == 0 ? 0 : imageScopes.Peek();
                if (StartsWith("[Product:If"))
                {
                    crossing = null;
                    EnsureDepth(stack.Count);
                    var opener = ReadConditionOpener();
                    stack.Add(opener);
                    position = opener.BodyStart;
                    continue;
                }

                bool legacyClose = stack.Count > floor && stack[^1].Legacy && StartsWith(LegacyEnd);
                if (legacyClose || StartsWith("[/Product:If"))
                {
                    int end = legacyClose ? position + LegacyEnd.Length : ConditionTokenEnd();
                    if (crossing is { } invalid && invalid.Floor == floor)
                    {
                        int orphan = invalid.Closers.FindIndex(marker => StartsWith(marker));
                        if (orphan >= 0)
                        {
                            result[invalid.Start] = new(end);
                            invalid.Closers.RemoveAt(orphan);
                            position = end;
                            continue;
                        }
                        crossing = null;
                    }
                    if (stack.Count > floor)
                    {
                        int top = stack.Count - 1;
                        int match = top;
                        while (match >= floor && (stack[match].Closing is not { } marker || !StartsWith(marker)))
                            match--;
                        if (match < floor)
                            match = top;
                        if (match < top && OnlyUnknownAfter(match))
                        {
                            FinishOpen(match + 1);
                            top = match;
                        }
                        var opener = stack[match];
                        bool complete = match == top && opener.Closing is { } expected && StartsWith(expected);
                        result[opener.Start] = complete
                            ? new(end, opener.BodyStart, position, opener.Condition, opener.Legacy)
                            : new(end);
                        if (match < top)
                        {
                            var remaining = new List<string>();
                            for (int i = match + 1; i <= top; i++)
                                if (stack[i].Closing is { } pending && !stack[i].Legacy)
                                    remaining.Add(pending);
                            crossing = (opener.Start, floor, remaining);
                        }
                        stack.RemoveRange(match, stack.Count - match);
                    }
                    position = end;
                    continue;
                }
                position++;
            }
            while (imageScopes.Count > 0)
                FinishOpen(imageScopes.Pop());
            FinishOpen(0);
            position = start;
            return result;

            bool OnlyUnknownAfter(int index)
            {
                for (int i = index + 1; i < stack.Count; i++)
                    if (!stack[i].Unknown)
                        return false;
                return true;
            }

            void FinishOpen(int floor)
            {
                // [Комментарий ИИ-агента]: Без закрывающего маркера литералом остаётся только открывающий.
                for (int i = floor; i < stack.Count; i++)
                {
                    var opening = stack[i];
                    result[opening.Start] = new(opening.BodyStart);
                }
                stack.RemoveRange(floor, stack.Count - floor);
            }
        }

        private Dictionary<int, LoopSpan> IndexLoops()
        {
            var result = new Dictionary<int, LoopSpan>();
            if (!Remaining.Contains("[foreach", StringComparison.Ordinal))
                return result;
            var openings = new Stack<(int Start, int BodyStart, int? CategoryId, bool Valid)>();
            const string opening = "[foreach";
            const string closing = "[/foreach]";
            const string parameter = " category_id=";

            for (int offset = position; offset < limit; offset++)
            {
                if (source[offset] != '[') continue;
                var rest = source.AsSpan(offset, limit - offset);
                if (rest.StartsWith("[Product:Images{", StringComparison.Ordinal))
                {
                    int lineEnd = rest.IndexOfAny('\r', '\n');
                    var line = lineEnd < 0 ? rest : rest[..lineEnd];
                    int galleryEnd = line.IndexOf("}]", StringComparison.Ordinal);
                    if (galleryEnd >= 0)
                    {
                        offset += galleryEnd + 1;
                        continue;
                    }
                }
                if (rest.StartsWith(closing, StringComparison.Ordinal))
                {
                    int end = offset + closing.Length;
                    if (openings.TryPop(out var start) && start.Valid)
                        result.Add(start.Start, new(start.BodyStart, offset, end, start.CategoryId));
                    offset = end - 1;
                    continue;
                }
                if (!rest.StartsWith(opening, StringComparison.Ordinal)) continue;

                var attributes = rest[opening.Length..];
                int stop = attributes.IndexOfAny("[]\r\n");
                if (stop < 0 || attributes[stop] != ']') continue;

                var argument = attributes[..stop];
                bool valid = argument.IsEmpty;
                int? category = null;
                if (argument.StartsWith(parameter, StringComparison.Ordinal) &&
                    TryReadNumber(argument[parameter.Length..], out int id) && id > 0)
                {
                    valid = true;
                    category = id;
                }
                if (!valid && !argument.IsEmpty && !char.IsWhiteSpace(argument[0])) continue;

                int bodyStart = offset + opening.Length + stop + 1;
                if (allowLoops) EnsureDepth(openings.Count);
                openings.Push((offset, bodyStart, category, valid));
                offset = bodyStart - 1;
            }
            return result;
        }

        private int ConditionTokenEnd()
        {
            int end = position + 1;
            while (end < limit && source[end] is not ('[' or ']' or '\r' or '\n' or '<'))
                end++;
            return end < limit && source[end] == ']' ? end + 1 : end;
        }

        private PublicGalleryNode ReadGallery(int depth, bool allowTags)
        {
            EnsureDepth(depth);
            const string opening = "[Product:Images{skip: ";
            const string left = "}{left_side: ";
            const string right = "}{right_side: ";
            const string closing = "}]";

            int openingOffset = position;
            if (!StartsWith(opening))
                throw InvalidGallery(openingOffset);

            position += opening.Length;
            var line = Remaining;
            int lineEnd = line.IndexOfAny('\r', '\n');
            if (lineEnd >= 0)
                line = line[..lineEnd];

            int end = line.IndexOf(closing, StringComparison.Ordinal);
            int leftMarker = end < 0 ? -1 : line[..end].IndexOf(left, StringComparison.Ordinal);
            if (leftMarker < 0 || !TryReadNumber(line[..leftMarker], out int skip))
                throw InvalidGallery(openingOffset);

            int leftStart = leftMarker + left.Length;
            int rightMarker = line[leftStart..end].IndexOf(right, StringComparison.Ordinal);
            if (rightMarker < 0)
                throw InvalidGallery(openingOffset);

            int rightStart = leftStart + rightMarker + right.Length;
            string fragment = string.Concat(line.Slice(leftStart, rightMarker), "\0", line[rightStart..end]);
            int fragmentOffset = position;
            position += end + closing.Length;

            // [Комментарий ИИ-агента]: Разбираем обе половины вместе, поскольку URL может размещаться внутри атрибута тега.
            try
            {
                int SourceOffset(int offset) => fragmentOffset +
                    (offset < rightMarker ? leftStart + offset : rightStart + Math.Max(0, offset - rightMarker - 1));
                var parser = new Parser(fragment, dependencies, rightMarker, replaceBoundary is null ? null :
                    (offset, length, text) => replaceBoundary(SourceOffset(offset), length, text), textMode: textMode,
                    upgradeToE21: upgradeToE21);
                return new PublicGalleryNode(skip, fragment, parser.ReadNodes(depth + 1, allowTags: allowTags),
                    openingOffset, position - openingOffset);
            }
            catch (PublicTemplateException error) when (error.Offset.HasValue)
            {
                int offset = error.Offset.Value;
                throw new PublicTemplateException(error.Message, fragmentOffset +
                    (offset < rightMarker ? leftStart + offset : rightStart + Math.Max(0, offset - rightMarker - 1)));
            }
        }

        private PublicTagNode ReadTag(PublicTagKind kind, string name, int depth)
        {
            EnsureDepth(depth);
            int openingOffset = position;
            position += name.Length + 1;

            var attributes = ImmutableArray.CreateBuilder<PublicTagAttribute>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                SkipWhitespace();
                if (StartsWith("/>"))
                {
                    position += 2;
                    return new PublicTagNode(kind, attributes.ToImmutable(), [], true, openingOffset, position - openingOffset);
                }
                if (StartsWith(">"))
                {
                    position++;
                    if (kind == PublicTagKind.Image)
                    {
                        var body = ReadNodes(depth + 1, openingOffset, name);
                        return new PublicTagNode(kind, attributes.ToImmutable(), body, false, openingOffset, position - openingOffset);
                    }

                    // [Комментарий ИИ-агента]: Пагинация заменяет тело тега, как и действующий Tag Helper.
                    var end = Remaining.IndexOf("</page-buttons", StringComparison.OrdinalIgnoreCase);
                    if (end < 0)
                        throw new PublicTemplateException($"Тег <{name}> не закрыт.", openingOffset);
                    position += end;
                    ReadEndTag(name);
                    return new PublicTagNode(kind, attributes.ToImmutable(), [], false, openingOffset, position - openingOffset);
                }

                var attribute = ReadAttribute(depth + 1);
                if (!names.Add(attribute.Name))
                    throw new PublicTemplateException($"Атрибут «{attribute.Name}» задан повторно.", attribute.Offset);
                attributes.Add(attribute);
            }
        }

        private PublicTagAttribute ReadAttribute(int depth)
        {
            int offset = position;
            while (position < limit && IsAttributeNameChar(source[position]))
                position++;

            if (position == offset)
                throw new PublicTemplateException("Ожидалось имя атрибута или закрытие тега.", position);

            string name = source[offset..position];
            SkipWhitespace();
            if (!StartsWith("="))
                return new PublicTagAttribute(name, default, offset);

            position++;
            SkipWhitespace();
            if (position == limit || source[position] == '>' || StartsWith("/>"))
                throw new PublicTemplateException($"Не задано значение атрибута «{name}».", position);

            bool quoted = source[position] is '\'' or '"';
            char quote = quoted ? source[position++] : '\0';
            int start = position;
            if (quoted)
            {
                int end = Remaining.IndexOf(quote);
                if (end < 0)
                    throw new PublicTemplateException($"Не закрыта кавычка атрибута «{name}».", start);
                position += end;
            }
            else
            {
                while (position < limit && !char.IsWhiteSpace(source[position]) && source[position] != '>' && !StartsWith("/>"))
                    position++;
            }

            int savedLimit = limit;
            var savedConditions = conditions;
            var savedLoops = loops;
            limit = position;
            position = start;
            conditions = null;
            loops = null;
            var value = ReadNodes(depth, allowTags: false);
            conditions = savedConditions;
            loops = savedLoops;
            limit = savedLimit;
            if (quoted)
                position++;
            return new PublicTagAttribute(name, value, offset);
        }

        private void ReadEndTag(string name)
        {
            position += name.Length + 2;
            SkipWhitespace();
            if (!StartsWith(">"))
                throw new PublicTemplateException($"Некорректный закрывающий тег </{name}>.", position);
            position++;
        }

        private void SkipWhitespace()
        {
            while (position < limit && char.IsWhiteSpace(source[position]))
                position++;
        }

        private int FindLiteralMarkupEnd()
        {
            string? closing = StartsWith("<!--") ? "-->" : StartsTag("<script") ? "</script" :
                StartsTag("<style") ? "</style" : null;
            if (closing is not null)
            {
                int end = Remaining.IndexOf(closing, StringComparison.OrdinalIgnoreCase);
                return end < 0 ? limit : position + end + closing.Length;
            }

            if (StartsTag("<image") || StartsTag("<page-buttons"))
                return position;

            int index = position + 1;
            if (index < limit && source[index] == '/')
                index++;
            if (index == limit || !char.IsAsciiLetter(source[index]))
                return position;

            return FindMarkupTagEnd(index);
        }

        private int FindMarkupTagEnd(int index)
        {
            char quote = '\0';
            for (; index < limit; index++)
            {
                if (quote != '\0')
                {
                    if (source[index] == quote)
                        quote = '\0';
                }
                else if (source[index] is '\'' or '"')
                    quote = source[index];
                else if (source[index] == '>')
                    return index + 1;
            }
            return limit;
        }

        private static bool IsAttributeNameChar(char value) => char.IsAsciiLetterOrDigit(value) || value is '-' or '_' or ':' or '.';

        private void EnsureDepth(int depth)
        {
            if (depth >= MaxConditionDepth)
                throw new PublicTemplateException("Превышена допустимая вложенность конструкций шаблона.", position);
        }

        private PublicCounterNode ReadCounter(int end, int openerLength)
        {
            if (end < position + openerLength)
                throw new PublicTemplateException("Счётчик не закрыт квадратной скобкой.", position);

            var digits = source.AsSpan(position + openerLength, end - position - openerLength);
            if (!TryReadNumber(digits, out int id))
                throw new PublicTemplateException("ID счётчика должен быть целым числом от 0 до 2147483647.", position);

            position = end + 1;
            return new PublicCounterNode(id);
        }

        private int FindBracketEnd()
        {
            int relative = Remaining[1..].IndexOfAny('[', ']');
            int end = position + 1 + relative;
            return relative >= 0 && source[end] == ']' ? end : -1;
        }

        private bool StartsWith(string prefix) => Remaining.StartsWith(prefix, StringComparison.Ordinal);
        private bool StartsCondition(string prefix) => StartsWith(prefix) &&
            (Remaining.Length == prefix.Length || !char.IsAsciiLetterOrDigit(Remaining[prefix.Length]) &&
                Remaining[prefix.Length] is not ('_' or '-'));

        private OpenCondition ReadConditionOpener()
        {
            foreach (var (opening, closing, condition, allowLegacy) in Conditions)
            {
                if (!StartsCondition(opening))
                    continue;

                int body = position + opening.Length + 1;
                if (StartsWith(opening + "]"))
                    return new(position, body, closing, condition, false, false);
                if (allowLegacy && StartsWith(opening + "("))
                    return new(position, body, LegacyEnd, condition, true, false);
                return new(position, ConditionTokenEnd(), null, condition, false, false);
            }

            return new(position, ConditionTokenEnd(), null, default, false, true);
        }

        private bool StartsTag(string prefix)
        {
            if (!Remaining.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            int end = position + prefix.Length;
            return end == limit || source[end] is '>' or '/' || char.IsWhiteSpace(source[end]);
        }

        private static bool TryReadNumber(ReadOnlySpan<char> digits, out int value) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            digits.IndexOfAnyExceptInRange('0', '9') < 0;

        private static PublicTemplateException InvalidGallery(int offset) =>
            new("Ожидались параметры галереи skip, left_side и right_side в одной строке.", offset);

        private void AddLiteral(ImmutableArray<PublicTemplateNode>.Builder nodes, int start, int end, int depth)
        {
            if (end <= start)
                return;

            // [Комментарий ИИ-агента]: Внутри условия прежний генератор передаёт пробелы как текст, вне него их мог убрать блок Razor.
            int afterBlock = depth == 0 ? FollowingLineBreak(start, end) : 0;
            int beforeBlock = depth == 0 ? LineIndentation(start, end) : 0;
            nodes.Add(new PublicLiteralNode(start, end - start, afterBlock, beforeBlock));
        }

        private int FollowingLineBreak(int start, int end)
        {
            int index = start;
            while (index < end && source[index] is ' ' or '\t')
                index++;

            if (index == end || source[index] is not ('\r' or '\n'))
                return 0;

            if (source[index] == '\r' && index + 1 < end && source[index + 1] == '\n')
                index++;
            return index + 1 - start;
        }

        private int LineIndentation(int start, int end)
        {
            int index = end;
            while (index > start && source[index - 1] is ' ' or '\t')
                index--;

            return index == 0 || source[index - 1] is '\r' or '\n' ? end - index : 0;
        }
    }
}
