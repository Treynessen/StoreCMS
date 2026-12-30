using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Database.Context;

namespace Treynessen.SettingsManagement;

public sealed class AdminPanelAddress(string relativePath)
{
    public const string Default = "admin";
    public const int MaximumPathLength = 256;
    public string RelativePath { get; } = relativePath;
    public PathString Path { get; } = new("/" + relativePath);

    internal static string Normalize(string value)
    {
        if (value is null || value.Length > MaximumPathLength + 1) return null;
        if (value.StartsWith('/')) value = value[1..];
        if (value.EndsWith('/')) value = value[..^1];
        return value.Length < MaximumPathLength && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*\z")
            ? value.ToLowerInvariant() : null;
    }

    public bool Matches(PathString path) => MatchesPath(path.Value, RelativePath);

    internal static bool MatchesPath(string path, string relativePath) =>
        string.Equals(path, "/" + relativePath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, "/" + relativePath + "/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsFeedPath(string path) =>
        string.Equals(path, "/feeds", StringComparison.OrdinalIgnoreCase) ||
        path?.StartsWith("/feeds/", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsSystemOrStoragePath(IWebHostEnvironment env, string relativePath)
    {
        string[] segments = relativePath.Split('/');
        if (IsFeedPath("/" + relativePath) || relativePath == "search" || segments[0] is "styles" or "scripts" or "images" or "settings" or "logs" or "app_data")
            return true;

        return Directory.Exists(env.WebRootPath) && HasStorageConflict(env.WebRootPath, segments, 0);
    }

    private static bool HasStorageConflict(string directory, string[] segments, int index) =>
        new DirectoryInfo(directory).EnumerateFileSystemInfos().Any(entry =>
            string.Equals(entry.Name, segments[index], StringComparison.OrdinalIgnoreCase)
            && (index == segments.Length - 1
                || entry is not DirectoryInfo
                || (entry.Attributes & FileAttributes.ReparsePoint) != 0
                || HasStorageConflict(entry.FullName, segments, index + 1)));

    internal static bool IsUsedByPublicContent(CMSDatabase db, string segment, HostString host = default)
    {
        string path = "/" + segment;
        var addresses = PublicAddresses(db);
        if (addresses.Any(value => EF.Functions.Collate(value, "C").ToLower() == path
            || EF.Functions.Collate(value, "C").ToLower() == path + "/"))
            return true;

        return db.Redirections.Select(r => r.RedirectionPath).AsEnumerable()
            .Any(target => RedirectsTo(target, segment, host));
    }

    internal static bool HasExistingFeedConflict(CMSDatabase db, IWebHostEnvironment env) =>
        (Directory.Exists(env.WebRootPath) && HasStorageConflict(env.WebRootPath, ["feeds"], 0)) ||
        PublicAddresses(db).Any(value => EF.Functions.Collate(value, "C").ToLower() == "/feeds" ||
            EF.Functions.Collate(value, "C").ToLower().StartsWith("/feeds/"));

    private static IQueryable<string> PublicAddresses(CMSDatabase db) =>
        db.UsualPages.Select(p => p.RequestPath)
            .Concat(db.CategoryPages.Select(p => p.RequestPath))
            .Concat(db.ProductPages.Select(p => p.RequestPath))
            .Concat(db.Redirections.Select(r => r.RequestPath));

    internal static bool RedirectsTo(string target, string segment, HostString host)
    {
        if (string.IsNullOrEmpty(target)) return false;
        if (target.StartsWith("//", StringComparison.Ordinal)) target = "https:" + target;
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            if (!host.HasValue || !string.Equals(uri.Host, host.Host, StringComparison.OrdinalIgnoreCase))
                return false;
            target = uri.AbsolutePath;
        }
        else
        {
            if (!target.StartsWith('/') || !Uri.TryCreate(new Uri("https://storecms.invalid"), target, out var local))
                return false;
            if (local.Host != "storecms.invalid")
                return host.HasValue && string.Equals(local.Host, host.Host, StringComparison.OrdinalIgnoreCase)
                    && MatchesPath(Uri.UnescapeDataString(local.AbsolutePath), segment);
            target = local.AbsolutePath;
        }
        return MatchesPath(Uri.UnescapeDataString(target), segment);
    }
}

internal sealed class AdminPanelPathConflictException : Exception;

internal sealed record AdminPanelPathReservation(string Active, string Saved)
{
    internal static AdminPanelPathReservation Read(HttpContext context)
    {
        var address = context.RequestServices.GetRequiredService<AdminPanelAddress>();
        var saved = context.RequestServices.GetRequiredService<ConfigurationHandler>().ReadAdminPanelSettings();
        return new(address.RelativePath, saved.RelativePath);
    }

    internal void CheckPath(string path)
    {
        if (AdminPanelAddress.IsFeedPath(path) ||
            AdminPanelAddress.MatchesPath(path, Active) || AdminPanelAddress.MatchesPath(path, Saved))
            throw new AdminPanelPathConflictException();
    }

    internal void CheckRedirection(string source, string destination, HostString host)
    {
        CheckPath(source);
        if (AdminPanelAddress.RedirectsTo(destination, Active, host) || AdminPanelAddress.RedirectsTo(destination, Saved, host))
            throw new AdminPanelPathConflictException();
    }
}
