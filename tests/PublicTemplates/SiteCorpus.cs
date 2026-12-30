using System.Text.Json;
using System.Text.RegularExpressions;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class SiteCorpus
{
    private static readonly (string Name, string Token)[] Features =
    [
        ("галерея", "[Product:Images{"), ("товарный список", "[ProductList]"), ("пагинация", "[PageButtons]"),
        ("тег изображения", "<image"), ("тег пагинации", "<page-buttons"), ("чанк", "[#")
    ];

    internal static void Scan(string backupPath, string historicalRoot)
    {
        using var backup = File.OpenRead(backupPath);
        using var document = JsonDocument.Parse(backup);
        var tables = document.RootElement.GetProperty("payload").GetProperty("tables");
        var templates = new List<ParsedPublicTemplate>();
        var chunks = new List<KeyValuePair<string, ParsedPublicTemplate>>();
        var matched = new List<string>();
        var features = Features.ToDictionary(feature => feature.Name, _ => 0);
        int failures = 0;

        foreach (string table in new[] { "Templates", "Chunks" })
        {
            int count = 0;
            foreach (var row in tables.GetProperty(table).GetProperty("rows").EnumerateArray())
            {
                string text = row.GetProperty("TemplateSource").GetString() ?? string.Empty;
                CountFeatures(text, features);
                try
                {
                    var parsed = PublicTemplateParser.Parse(text);
                    if (table == "Templates")
                        templates.Add(parsed);
                    else
                        chunks.Add(KeyValuePair.Create(row.GetProperty("Name").GetString()!, parsed));
                }
                catch (PublicTemplateException error)
                {
                    failures++;
                    Console.WriteLine($"Не разобрана строка {table}/{row.GetProperty("ID").GetInt32()} (смещение {error.Offset}).");
                }

                string path = row.GetProperty("TemplatePath").GetString() ?? string.Empty;
                if (TryFindHistoricalFile(historicalRoot, table, path) is { } file)
                    matched.Add(file);
                count++;
            }
            Console.WriteLine($"Снимок БД: {table}, строк {count}.");
        }

        string settings = Path.Combine(historicalRoot, "Settings");
        var productBlock = PublicTemplateParser.Parse(File.ReadAllText(Path.Combine(settings, "product_block.template")));
        if (failures == 0)
        {
            var snapshot = PublicTemplateSet.Create(chunks, productBlock);
            int unresolved = templates.Concat(chunks.Select(chunk => chunk.Value)).Append(productBlock)
                .SelectMany(template => template.ChunkReferences).Count(reference => snapshot.FindChunk(reference.Name) is null);
            Console.WriteLine($"Граф проверен с историческим товарным блоком, неразрешённых вхождений чанков {unresolved}.");
        }

        Console.WriteLine($"Разобрано шаблонов {templates.Count}, чанков {chunks.Count}, ошибок {failures}.");
        foreach (var feature in features)
            Console.WriteLine($"Вхождений «{feature.Key}» в DSL снимка БД: {feature.Value}.");

        int oldHostingFiles = 0;
        int oldGalleryFiles = 0;
        int legacyPartialFiles = 0;
        foreach (string file in matched)
        {
            string razor = File.ReadAllText(file);
            if (razor.Contains("IHostingEnvironment", StringComparison.Ordinal)) oldHostingFiles++;
            if (razor.Contains("GetProductImageUrls", StringComparison.Ordinal)) oldGalleryFiles++;
            if (Regex.IsMatch(razor, @"catch\s*\{\s*\}")) legacyPartialFiles++;
        }

        Console.WriteLine($"Исторический файловый комплект: сопоставлено {matched.Count} путей; " +
            $"старый тип окружения в {oldHostingFiles} файлах, вызов галереи в {oldGalleryFiles}, пустой catch в {legacyPartialFiles}.");
        string blockRazor = File.ReadAllText(Path.Combine(settings, "product_block.cshtml"));
        Console.WriteLine($"Товарный блок: медиазона 150×115 в историческом CSHTML — " +
            (Regex.IsMatch(blockRazor, @"height\s*:\s*115px") && Regex.IsMatch(blockRazor, @"width\s*:\s*150px") ? "найдена." : "не подтверждена."));
    }

    private static void CountFeatures(string text, Dictionary<string, int> counts)
    {
        foreach (var (name, token) in Features)
            counts[name] += Regex.Matches(text, Regex.Escape(token), RegexOptions.CultureInvariant).Count;
    }

    private static string? TryFindHistoricalFile(string root, string table, string virtualPath)
    {
        string prefix = "~/Views/" + table + "/";
        if (!virtualPath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string file = virtualPath[prefix.Length..];
        if (!file.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) || file.IndexOfAny(['/', '\\', ':']) >= 0)
            return null;

        string path = Path.Combine(root, "Views", table, file);
        return File.Exists(path) ? path : null;
    }
}
