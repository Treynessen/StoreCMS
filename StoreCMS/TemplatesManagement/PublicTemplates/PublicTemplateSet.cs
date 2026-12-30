#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal sealed class PublicTemplateSet
{
    internal const int MaxChunkDepth = 64;

    private readonly ImmutableDictionary<string, ParsedPublicTemplate> chunks;

    internal ParsedPublicTemplate? ProductBlock { get; }

    private PublicTemplateSet(ImmutableDictionary<string, ParsedPublicTemplate> chunks, ParsedPublicTemplate? productBlock)
    {
        this.chunks = chunks;
        ProductBlock = productBlock;
    }

    internal static PublicTemplateSet Create(IEnumerable<KeyValuePair<string, ParsedPublicTemplate>> definitions,
        ParsedPublicTemplate? productBlock = null)
    {
        var chunks = ImmutableDictionary.CreateBuilder<string, ParsedPublicTemplate>(StringComparer.Ordinal);
        foreach (var (name, template) in definitions)
        {
            if (chunks.ContainsKey(name))
                throw new PublicTemplateException($"Повторное имя чанка «{name}».");
            chunks.Add(name, template);
        }

        var snapshot = new PublicTemplateSet(chunks.ToImmutable(), productBlock);
        snapshot.ValidateDependencies();
        return snapshot;
    }

    internal ParsedPublicTemplate? FindChunk(string name) => chunks.GetValueOrDefault(name);

    private void ValidateDependencies()
    {
        var knownDepths = new Dictionary<Dependency, int>();
        var path = new List<Dependency>();
        foreach (string name in chunks.Keys)
            GetDepth(new Dependency(name), knownDepths, path);
        if (ProductBlock is not null)
            GetDepth(Dependency.ProductBlock, knownDepths, path);
    }

    private int GetDepth(Dependency dependency, Dictionary<Dependency, int> knownDepths, List<Dependency> path)
    {
        if (knownDepths.TryGetValue(dependency, out int depth))
            return depth;

        int cycleStart = path.IndexOf(dependency);
        if (cycleStart >= 0)
        {
            string cycle = string.Join(" → ", path.GetRange(cycleStart, path.Count - cycleStart));
            throw new PublicTemplateException($"Обнаружен цикл публичных представлений: {cycle} → {dependency}.");
        }

        if (path.Count == MaxChunkDepth)
            throw DepthExceeded(dependency);

        var template = dependency.ChunkName is { } name ? chunks[name] : ProductBlock!;
        path.Add(dependency);
        depth = 1;
        foreach (var reference in template.ChunkReferences)
        {
            if (chunks.ContainsKey(reference.Name))
                depth = Math.Max(depth, 1 + GetDepth(new Dependency(reference.Name), knownDepths, path));
        }
        if (template.UsesProductList && ProductBlock is not null)
            depth = Math.Max(depth, 1 + GetDepth(Dependency.ProductBlock, knownDepths, path));

        path.RemoveAt(path.Count - 1);

        if (depth > MaxChunkDepth)
            throw DepthExceeded(dependency);

        knownDepths.Add(dependency, depth);
        return depth;
    }

    private static PublicTemplateException DepthExceeded(Dependency dependency) =>
        new($"Превышена допустимая вложенность публичных представлений для «{dependency}».");

    private readonly record struct Dependency(string? ChunkName)
    {
        internal static Dependency ProductBlock => new(null);
        public override string ToString() => ChunkName ?? "товарный блок";
    }
}
