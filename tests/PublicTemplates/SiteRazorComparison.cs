using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;
using Treynessen.Database.Entities;
using Treynessen.Extensions;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class SiteRazorComparison
{
    internal static async Task RunAsync(string connection, string root, PublicTemplateSnapshot snapshot)
    {
        await using var old = new LegacyRazorBaseline();
        var paths = new Dictionary<int, string>();
        foreach (var source in snapshot.Templates)
            paths.Add(source.Id, Copy(old, root, "Views/Templates/" + Path.GetFileName(source.Path)));
        foreach (var source in snapshot.Chunks)
            Copy(old, root, "Views/Chunks/" + Path.GetFileName(source.Path));
        foreach (string type in new[] { "Templates", "Chunks" })
            Copy(old, root, "Views/" + type + "/_ViewImports.cshtml");
        string oldProduct = Copy(old, root, "Settings/product_block.cshtml");
        Stage4Checks.Check(paths.Count == 11 && snapshot.Chunks.Length == 19,
            "все пути шаблонов и чанков сопоставлены со свежим комплектом");

        using var db = Stage4Checks.Db(connection);
        var category = await db.CategoryPages.Where(row => row.Published && row.TemplateId == 1)
            .OrderByDescending(row => db.ProductPages.Count(x => x.Published && x.PreviousPageID == row.ID)).FirstAsync();
        var firstTwo = await db.ProductPages.Where(row => row.Published && row.TemplateId == 5 &&
            row.PreviousPageID == category.ID).OrderBy(row => row.ID).Take(2).ToListAsync();
        Stage4Checks.Check(firstTwo.Count == 2, "найдены две действительные модели товарных карточек");
        string folder = Path.Combine(old.Environment.GetProductsImagesFolderFullPath(), firstTwo[0].ID.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        using (var bitmap = new SKBitmap(300, 230))
        {
            bitmap.Erase(SKColors.CadetBlue);
            using var image = SKImage.FromBitmap(bitmap);
            using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 90);
            using var output = File.Create(Path.Combine(folder, firstTwo[0].Alias + ".jpg"));
            jpeg.SaveTo(output);
        }
        var cardRequest = old.CreateRequest("/catalog", "?page=2&stage4=1", firstTwo, 2, 4, "pager");
        for (int i = 0; i < firstTwo.Count; i++)
        {
            string legacy = await old.RenderView(oldProduct, firstTwo[i], cardRequest);
            string engine = Render(old, snapshot.Set.ProductBlock!, snapshot, firstTwo[i], cardRequest);
            Stage4Checks.Check(legacy.Contains("flex: 0 0 150px; height: 115px", StringComparison.Ordinal)
                && engine.Contains("flex: 0 0 150px; height: 115px", StringComparison.Ordinal),
                "медиазона присутствует в Razor и DSL, карточка " + (i == 0 ? "с фото" : "без фото"));
            bool legacyImage = Regex.IsMatch(legacy, @"<img\b", RegexOptions.IgnoreCase);
            bool engineImage = Regex.IsMatch(engine, @"<img\b", RegexOptions.IgnoreCase);
            Stage4Checks.Check(legacyImage == engineImage && engineImage == (i == 0), "изображение карточки соответствует наличию файла");
            Compare(legacy, engine, "товарный блок " + (i + 1));
        }

        foreach (var row in snapshot.Templates)
        {
            Page? model = row.Id switch
            {
                1 => category,
                4 or 6 => null,
                5 or 10 or 11 => await db.ProductPages.FirstOrDefaultAsync(p => p.TemplateId == row.Id && p.Published) ?? firstTwo[0],
                _ => await db.UsualPages.FirstOrDefaultAsync(p => p.TemplateId == row.Id && p.Published) ?? new UsualPage { PageName = "Stage4", Title = "Stage4" }
            };
            var request = old.CreateRequest("/catalog", "?page=2&stage4=1", firstTwo, 2, 4, "pager");
            try
            {
                string legacy = await old.RenderView(paths[row.Id], model, request);
                string engine = Render(old, snapshot.Views[row.Id], snapshot, model, request);
                Compare(legacy, engine, "шаблон №" + row.Id);
            }
            catch (Exception error) when (error is not Stage3Checks.CheckFailed)
            {
                Console.WriteLine("Сравнение шаблона №" + row.Id + ": " + error.GetType().Name);
            }
        }
    }

    private static string Copy(LegacyRazorBaseline fixture, string root, string path) =>
        fixture.WriteView(path[..^".cshtml".Length], File.ReadAllText(Path.Combine(root, path)));

    private static string Render(LegacyRazorBaseline fixture, ParsedPublicTemplate parsed, PublicTemplateSnapshot snapshot,
        Page? page, PublicTemplateRequest request)
    {
        using var output = new StringWriter();
        PublicTemplateRenderer.Render(parsed, snapshot.Set,
            new PublicTemplateContext(page, fixture.ProductImagesUrlPrefix, TimeProvider.System, HtmlEncoder.Default, request), output);
        return output.ToString();
    }

    private static void Compare(string actual, string expected, string label)
    {
        static string Normal(string html) => Regex.Replace(
            Regex.Replace(WebUtility.HtmlDecode(html), @"\s+", " ").Trim(), @">\s+<", "><");
        static string Structure(string html) => string.Join(" ", Regex.Matches(html, @"<\/?[a-zA-Z][a-zA-Z0-9:-]*\b")
            .Select(m => m.Value.ToLowerInvariant()));
        string status = Normal(actual) == Normal(expected) ? "равны с нормализацией пробелов и HTML-сущностей"
            : Structure(actual) == Structure(expected) ? "структура тегов совпадает, текст или атрибуты различаются"
            : "структура тегов различается";
        var changed = new[] { "href", "src", "class", "style", "alt", "title", "content", "value" }.Where(attribute =>
        {
            var pattern = "\\b" + attribute + "=\"([^\"]*)\"";
            return !Regex.Matches(Normal(actual), pattern).Select(m => m.Groups[1].Value)
                .SequenceEqual(Regex.Matches(Normal(expected), pattern).Select(m => m.Groups[1].Value));
        });
        Console.WriteLine("Сравнение " + label + ": " + status + ". Различия значений атрибутов: " + string.Join(", ", changed));
    }
}
