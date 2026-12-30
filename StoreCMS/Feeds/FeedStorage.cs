#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using Treynessen.Extensions;
using Treynessen.LogManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Feeds;

internal sealed class FeedStorage(IWebHostEnvironment environment, ILogger<FeedStorage> logger)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);
    private static readonly UTF8Encoding Encoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string directory = Path.Combine(environment.ContentRootPath, "feeds");
    private readonly SemaphoreSlim generation = new(1, 1);

    internal void Initialize(PublicTemplateSnapshot snapshot)
    {
        if ((Directory.CreateDirectory(directory).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог готовых фидов должен быть обычным каталогом.");

        var active = snapshot.Feeds.Values.Select(feed => feed.CacheFileName).ToHashSet(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (!active.Contains(name) && IsCacheFile(name))
                DeleteCacheFile(path);
        }
    }

    internal static void ClearAfterRestore(string contentRoot)
    {
        string path = Path.Combine(contentRoot, "feeds");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Каталог готовых фидов должен быть обычным каталогом.");

        foreach (string file in Directory.EnumerateFiles(path))
            if (IsCacheFile(Path.GetFileName(file)))
                File.Delete(file);
    }

    private static bool IsCacheFile(string name) =>
        Regex.IsMatch(name, @"\Afeed-(?:-?[0-9]+-[A-F0-9]{64}\.cache|[a-f0-9]{32}\.tmp)\z");

    internal void Invalidate(PublicTemplateSnapshot prior, PublicTemplateSnapshot updated)
    {
        foreach (var (key, feed) in prior.Feeds)
        {
            if (!updated.Feeds.TryGetValue(key, out var current) || current.CacheFileName != feed.CacheFileName)
                DeleteCacheFile(Path.Combine(directory, feed.CacheFileName));
        }
    }

    internal async Task<FileStream?> OpenAsync(PublicFeed feed, PublicTemplateSet templates, CMSDatabase database,
        HttpContext http, HtmlEncoder encoder, PublicFeedFormat format)
    {
        string path = Path.Combine(directory, feed.CacheFileName);
        string? temporary = null;
        FileStream? cached = null;
        bool entered = false;
        var token = http.RequestAborted;
        try
        {
            cached = OpenFile(path);
            if (IsFresh(cached))
                return TakeCached();
            if (!(entered = generation.Wait(0, token)))
                return TakeCached();

            // [Комментарий ИИ-агента]: Пока получали разрешение, другой запрос мог уже обновить файл.
            cached?.Dispose();
            cached = OpenFile(path);
            if (IsFresh(cached))
                return TakeCached();
            cached?.Dispose();
            cached = null;

            var products = await SelectProductsAsync(feed.Template.FeedSelection, database, format, token);
            temporary = Path.Combine(directory, $"feed-{Guid.NewGuid():N}.tmp");
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, Encoding))
            {
                var request = new PublicTemplateRequest(http, environment);
                var context = new PublicTemplateContext(null, environment.GetProductsImagesFolderSrc(), TimeProvider.System,
                    encoder, request, products);
                PublicTemplateRenderer.Render(feed.Template, templates, context, writer, token);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            return OpenFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NpgsqlException or
            PublicTemplateException or EncoderFallbackException)
        {
            token.ThrowIfCancellationRequested();
            logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.FeedGenerationFailed, Operation.PublicPage,
                ObjectId: feed.Source.Id));
            try { return OpenFile(path); }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException) { return null; }
        }
        finally
        {
            cached?.Dispose();
            if (temporary is not null)
                DeleteCacheFile(temporary);
            if (entered)
                generation.Release();
        }

        FileStream? TakeCached()
        {
            var stream = cached;
            cached = null;
            return stream;
        }
    }

    private static async Task<PublicFeedRender> SelectProductsAsync(PublicFeedSelection? selection, CMSDatabase database,
        PublicFeedFormat format, CancellationToken token)
    {
        if (selection is null)
            return new(format, [], new Dictionary<int, List<ProductPage>>());

        var query = database.ProductPages.AsNoTracking();
        if (!selection.AllProducts)
        {
            int[] categories = selection.CategoryIds.ToArray();
            query = query.Where(product => categories.Contains(product.PreviousPageID));
        }
        var rows = await query.OrderBy(product => product.ID).ToListAsync(token);
        var groups = new Dictionary<int, List<ProductPage>>();
        if (!selection.CategoryIds.IsEmpty)
        {
            foreach (var product in rows)
            {
                int category = product.PreviousPageID;
                if (!selection.CategoryIds.Contains(category)) continue;
                if (!groups.TryGetValue(category, out var group))
                    groups.Add(category, group = []);
                group.Add(product);
            }
        }
        return new(format, selection.AllProducts ? rows : [], groups);
    }

    private static bool IsFresh(FileStream? file)
    {
        if (file is null) return false;
        TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file.SafeFileHandle);
        return age >= TimeSpan.Zero && age < Lifetime;
    }

    private static FileStream? OpenFile(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { return null; }
    }

    private void DeleteCacheFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.FeedCacheCleanupFailed, Operation.PublicPage,
                FailureStage.Cleanup));
        }
    }
}
