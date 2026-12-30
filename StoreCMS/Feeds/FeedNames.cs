#nullable enable

using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Treynessen.Feeds;

internal static class FeedNames
{
    internal const int NameLimit = 100;
    internal const int FileNameLimit = 255;
    internal const string NamePattern = "[a-z0-9_-]+";
    internal const string ReservedNamePattern = "(?:con|prn|aux|nul|com[0-9]|lpt[0-9])";
    internal const string ExtensionPattern = """[^<>:"/\\|?*\p{Cc}]+(?<![. ])""";

    internal static bool IsName(string? name) =>
        name is { Length: > 0 and <= NameLimit } &&
        Regex.IsMatch(name, $@"\A{NamePattern}\z") &&
        !Regex.IsMatch(name, $@"\A{ReservedNamePattern}\z");

    internal static string? NormalizeExtension(string? extension) =>
        extension is { Length: <= FileNameLimit }
            ? string.Create(extension.Length, extension, (target, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                    target[i] = source[i] is >= 'A' and <= 'Z' ? char.ToLowerInvariant(source[i]) : source[i];
            })
            : null;

    internal static bool IsFileName(string? name, string? extension) =>
        IsName(name) &&
        extension is { Length: > 0 and < FileNameLimit } &&
        extension == NormalizeExtension(extension) &&
        !Regex.IsMatch(extension, @"[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]") &&
        Regex.IsMatch(extension, $@"\A{ExtensionPattern}\z") &&
        name!.Length + 1 + Encoding.UTF8.GetByteCount(extension) <= FileNameLimit;

    internal static string PublicPath(string name, string extension) =>
        "/feeds/" + name + "." + Uri.EscapeDataString(extension);
}
