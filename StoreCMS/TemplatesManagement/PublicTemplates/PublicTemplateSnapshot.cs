#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal sealed class PublicTemplateProductBlockRequiredException() :
    PublicTemplateException("Для списка товаров сначала сохраните исходник товарного блока.");

internal sealed record PublicTemplateSource(int Id, string Name, string? Source, string Path);

internal sealed record PublicFeedSource(int Id, string Name, string Extension, string Source, string RowVersion);

internal sealed record PublicFeed(PublicFeedSource Source, ParsedPublicTemplate Template, string CacheFileName);

internal sealed class PublicTemplateSourceException(string label, PublicTemplateException error) : PublicTemplateException(
    $"{label}{(error.Offset is int offset ? $" (позиция {offset + 1})" : string.Empty)}. {error.Message}", error.Offset)
{
    internal string Location => $"{label}{(Offset is int offset ? $" (позиция {offset + 1})" : string.Empty)}";
}

internal sealed class PublicTemplateSnapshot
{
    internal ImmutableArray<PublicTemplateSource> Templates { get; }
    internal ImmutableArray<PublicTemplateSource> Chunks { get; }
    internal string? ProductBlockSource { get; }
    internal ImmutableDictionary<int, ParsedPublicTemplate> Views { get; }
    internal PublicTemplateSet Set { get; }
    internal ImmutableArray<PublicFeedSource> FeedSources { get; }
    internal ImmutableDictionary<(string Name, string Extension), PublicFeed> Feeds { get; }
    internal PublicTemplateSet FeedSet { get; }

    private PublicTemplateSnapshot(ImmutableArray<PublicTemplateSource> templates,
        ImmutableArray<PublicTemplateSource> chunks, string? productBlock, ImmutableArray<PublicFeedSource> feeds)
    {
        Templates = templates;
        Chunks = chunks;
        ProductBlockSource = productBlock;
        Views = templates.ToImmutableDictionary(row => row.Id, row => Parse(row.Source, $"Шаблон №{row.Id}"));
        var parsedChunks = chunks.Select(row => KeyValuePair.Create(row.Name, Parse(row.Source, $"Чанк №{row.Id}"))).ToArray();
        if (productBlock is not null && string.IsNullOrWhiteSpace(productBlock))
            throw new PublicTemplateException("Товарный блок должен содержать непустой исходник.");
        var parsedBlock = productBlock is null ? null : Parse(productBlock, "Товарный блок");
        if (parsedBlock is null && (Views.Values.Any(view => view.UsesProductList) || parsedChunks.Any(chunk => chunk.Value.UsesProductList)))
            throw new PublicTemplateProductBlockRequiredException();
        Set = PublicTemplateSet.Create(parsedChunks, parsedBlock);
        FeedSources = feeds;
        var parsedFeeds = feeds.Select(row => (Row: row, Template: ParseFeed(row.Source, $"Фид №{row.Id}", allowLoops: true))).ToArray();
        var availableChunks = chunks.ToDictionary(row => row.Name, StringComparer.Ordinal);
        var feedChunks = new Dictionary<string, ParsedPublicTemplate>(StringComparer.Ordinal);
        var names = new Queue<string>(parsedFeeds.SelectMany(feed => feed.Template.ChunkReferences).Select(chunk => chunk.Name));
        while (names.TryDequeue(out var name))
        {
            if (feedChunks.ContainsKey(name) || !availableChunks.TryGetValue(name, out var chunk))
                continue;
            var parsed = ParseFeed(chunk.Source, $"Чанк №{chunk.Id}", allowLoops: false);
            feedChunks.Add(name, parsed);
            foreach (var reference in parsed.ChunkReferences)
                names.Enqueue(reference.Name);
        }
        FeedSet = PublicTemplateSet.Create(feedChunks);

        // [Комментарий ИИ-агента]: Имя файла зависит от исходника и доступных чанков, поэтому после сбоя старую версию нельзя выдать новой.
        Feeds = parsedFeeds.ToImmutableDictionary(feed => (feed.Row.Name, feed.Row.Extension), feed =>
        {
            var dependencies = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var pending = new Queue<PublicChunkNode>(feed.Template.ChunkReferences);
            while (pending.TryDequeue(out var reference))
            {
                if (!feedChunks.TryGetValue(reference.Name, out var chunk) || !dependencies.TryAdd(reference.Name, chunk.Source))
                    continue;
                foreach (var child in chunk.ChunkReferences)
                    pending.Enqueue(child);
            }
            string version = Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new { Revision = 4, feed.Row, Chunks = dependencies })));
            return new PublicFeed(feed.Row, feed.Template, $"feed-{feed.Row.Id}-{version}.cache");
        });
    }

    internal static PublicTemplateSnapshot Build(IEnumerable<PublicTemplateSource> templates,
        IEnumerable<PublicTemplateSource> chunks, string? productBlock, IEnumerable<PublicFeedSource>? feeds = null) =>
        new(templates.OrderBy(row => row.Id).ToImmutableArray(), chunks.OrderBy(row => row.Id).ToImmutableArray(), productBlock,
            feeds?.OrderBy(row => row.Id).ToImmutableArray() ?? []);

    internal bool SameData(PublicTemplateSnapshot other) => Templates.SequenceEqual(other.Templates) &&
        Chunks.SequenceEqual(other.Chunks) && FeedSources.SequenceEqual(other.FeedSources) &&
        string.Equals(ProductBlockSource, other.ProductBlockSource, StringComparison.Ordinal);

    internal static async Task<PublicTemplateSnapshot> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        var (templates, chunks, block) = await ReadStoredAsync(connection, transaction, token);
        return Build(templates, chunks, block, await ReadFeedsAsync(connection, transaction, token));
    }

    internal static async Task UpgradeToE21Async(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var (templates, chunks, block) = await ReadStoredAsync(connection, transaction, token);
        var convertedTemplates = ConvertSources(templates, "Шаблон", token);
        var convertedChunks = ConvertSources(chunks, "Чанк", token);
        string? convertedBlock = ConvertSource(block, "Товарный блок");
        var feeds = await ReadFeedsAsync(connection, transaction, token);
        var convertedFeeds = feeds.Select(row =>
        {
            token.ThrowIfCancellationRequested();
            return row with
            {
                Source = ConvertSource(row.Source, $"Фид №{row.Id}", isFeed: true)!
            };
        }).ToArray();
        _ = Build(convertedTemplates, convertedChunks, convertedBlock, convertedFeeds);
        bool changed = await UpdateSourcesAsync(connection, transaction, "Templates", templates, convertedTemplates, token);
        changed |= await UpdateSourcesAsync(connection, transaction, "Chunks", chunks, convertedChunks, token);
        if (block != convertedBlock)
        {
            await UpdateSourceAsync(connection, transaction, "ProductBlock", 0, convertedBlock!, token);
            changed = true;
        }
        bool feedsChanged = false;
        for (int i = 0; i < feeds.Count; i++)
        {
            if (feeds[i].Source == convertedFeeds[i].Source)
                continue;
            await UpdateSourceAsync(connection, transaction, "Feeds", convertedFeeds[i].Id, convertedFeeds[i].Source, token);
            feedsChanged = true;
        }
        if (feedsChanged)
        {
            var written = await ReadFeedsAsync(connection, transaction, token);
            if (!written.Select(row => row with { RowVersion = "" })
                .SequenceEqual(convertedFeeds.Select(row => row with { RowVersion = "" })))
                throw new PublicTemplateException("Записанные исходники фидов отличаются от проверенного преобразования.");
        }
        if (changed)
        {
            var (writtenTemplates, writtenChunks, writtenBlock) = await ReadStoredAsync(connection, transaction, token);
            if (!convertedTemplates.SequenceEqual(writtenTemplates) || !convertedChunks.SequenceEqual(writtenChunks) ||
                !string.Equals(convertedBlock, writtenBlock, StringComparison.Ordinal))
                throw new PublicTemplateException("Записанные исходники отличаются от проверенного преобразования условий.");
        }
    }

    private static async Task<(List<PublicTemplateSource> Templates, List<PublicTemplateSource> Chunks, string? Block)>
        ReadStoredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var templates = await ReadSourcesAsync(connection, transaction, "Templates", token);
        var chunks = await ReadSourcesAsync(connection, transaction, "Chunks", token);
        await using var command = new NpgsqlCommand("""SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""", connection, transaction);
        return (templates, chunks, await command.ExecuteScalarAsync(token) as string);
    }

    private static PublicTemplateSource[] ConvertSources(List<PublicTemplateSource> rows, string label, CancellationToken token)
    {
        var result = new PublicTemplateSource[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            string? source = ConvertSource(row.Source, $"{label} №{row.Id}");
            result[i] = source == row.Source ? row : row with { Source = source };
        }
        return result;
    }

    private static string? ConvertSource(string? source, string label, bool isFeed = false)
    {
        try { return PublicTemplateParser.ConvertToE21(source, isFeed); }
        catch (PublicTemplateException error) { throw new PublicTemplateSourceException(label, error); }
    }

    private static async Task<bool> UpdateSourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, List<PublicTemplateSource> before, PublicTemplateSource[] after, CancellationToken token)
    {
        bool changed = false;
        for (int i = 0; i < before.Count; i++)
        {
            if (ReferenceEquals(before[i], after[i]))
                continue;
            await UpdateSourceAsync(connection, transaction, table, after[i].Id, after[i].Source!, token);
            changed = true;
        }
        return changed;
    }

    private static async Task UpdateSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, int id, string source, CancellationToken token)
    {
        string sql = $"""UPDATE public."{table}" SET "TemplateSource"=@source WHERE "ID"=@id""";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("id", id);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Не удалось обновить исходник публичного шаблона.");
    }

    private static async Task<List<PublicTemplateSource>> ReadSourcesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string table, CancellationToken token)
    {
        string sql = $"SELECT \"ID\",\"Name\",\"TemplateSource\",\"TemplatePath\" FROM public.\"{table}\" ORDER BY \"ID\"";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<PublicTemplateSource>();
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    private static async Task<List<PublicFeedSource>> ReadFeedsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""SELECT "ID","Name","Extension","TemplateSource",xmin::text FROM public."Feeds" ORDER BY "ID" """,
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<PublicFeedSource>();
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return rows;
    }

    private static ParsedPublicTemplate ParseFeed(string? source, string label, bool allowLoops)
    {
        try { return PublicTemplateParser.ParseFeed(source ?? string.Empty, allowLoops); }
        catch (PublicTemplateException error) { throw new PublicTemplateSourceException(label, error); }
    }

    private static ParsedPublicTemplate Parse(string? source, string label)
    {
        try { return PublicTemplateParser.Parse(source); }
        catch (PublicTemplateException error) { throw new PublicTemplateSourceException(label, error); }
    }
}
