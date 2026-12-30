using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json.Nodes;

namespace Treynessen.Security.Installation;

internal static class InstallationManifest
{
    internal static readonly IReadOnlyList<string> ApplicationTables = Array.AsReadOnly(new[] {
        "AdminPanelLogs", "CategoryPages", "Chunks", "ConnectedUsers", "Images", "ProductPages", "Redirections",
        "SecurityInstallation", "SynonymsForStrings", "Templates", "UserTypes", "Users", "UsualPages", "VisitedPages", "Visitors"
    });
    private static readonly IReadOnlyList<string> CurrentTables = Array.AsReadOnly(
        ApplicationTables.Where(table => table != "Images").ToArray());
    private static readonly IReadOnlyList<string> PublicTemplateTables = Array.AsReadOnly(
        CurrentTables.Append("ProductBlock").ToArray());

    private static readonly IReadOnlyList<string> FeedTables = Array.AsReadOnly(
        PublicTemplateTables.Append("Feeds").ToArray());

    internal static IReadOnlyList<string> GetApplicationTables(bool automatic, bool publicTemplates = true, bool feeds = true) =>
        !automatic ? ApplicationTables : !publicTemplates ? CurrentTables : feeds ? FeedTables : PublicTemplateTables;
    private static readonly string Json = ReadResource();
    private static string ReadResource()
    {
        using var resource = typeof(InstallationManifest).Assembly.GetManifestResourceStream("StoreCMS.Installation.E13Manifest.json")
            ?? throw new InvalidOperationException("Отсутствует встроенный контракт E1.3.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }
    // [Комментарий ИИ-агента]: Каждый вызывающий получает копию, чтобы тестовый снимок не мог изменить эталон в памяти.
    internal static JsonObject LoadFacts(bool automatic = false, bool publicTemplates = true, bool productArticle = true,
        bool feeds = false, bool stock = false)
    {
        if (!automatic) return JsonNode.Parse(Json)["facts"].AsObject();
        using var stream = typeof(InstallationManifest).Assembly.GetManifestResourceStream("StoreCMS.Installation.E17Manifest.json");
        using var reader = new StreamReader(stream);
        var facts = JsonNode.Parse(reader.ReadToEnd())["facts"].AsObject();
        if (publicTemplates)
        {
            using var extension = typeof(InstallationManifest).Assembly.GetManifestResourceStream("StoreCMS.Installation.PublicTemplatesFacts.json");
            using var extensionReader = new StreamReader(extension);
            foreach (var section in JsonNode.Parse(extensionReader.ReadToEnd()).AsObject())
                foreach (var row in section.Value.AsArray())
                    facts[section.Key].AsArray().Add(row.DeepClone());
        }
        if (publicTemplates && productArticle)
        {
            var columns = facts["columns"].AsArray();
            var article = columns.Single(row => (string)row["table"] == "ProductPages" && (string)row["column"] == "Barcode").DeepClone();
            article["column"] = "Article";
            article["ordinal"] = columns.Where(row => (string)row["table"] == "ProductPages").Max(row => (int)row["ordinal"]) + 1;
            columns.Add(article);
            facts["migrationHistory"].AsArray().Add(new JsonObject
            {
                ["id"] = "20261228130000_ProductArticle",
                ["version"] = "10.0.13"
            });
        }
        if (publicTemplates && productArticle && feeds)
        {
            using var extension = typeof(InstallationManifest).Assembly.GetManifestResourceStream("StoreCMS.Installation.FeedsFacts.json");
            using var extensionReader = new StreamReader(extension);
            foreach (var section in JsonNode.Parse(extensionReader.ReadToEnd()).AsObject())
                foreach (var row in section.Value.AsArray())
                    facts[section.Key].AsArray().Add(row.DeepClone());
            if (stock)
            {
                var columns = facts["columns"].AsArray();
                var availability = columns.Single(row => (string)row["table"] == "ProductPages" &&
                    (string)row["column"] == "SpecialProduct").DeepClone();
                availability["column"] = "InStock";
                availability["ordinal"] = columns.Where(row => (string)row["table"] == "ProductPages")
                    .Max(row => (int)row["ordinal"]) + 1;
                availability["default"] = "true";
                columns.Add(availability);
                var notNull = facts["nullConstraints"].AsArray();
                var required = notNull.Single(row => (string)row["table"] == "ProductPages" &&
                    (string)row["column"] == "SpecialProduct").DeepClone();
                required["column"] = "InStock";
                notNull.Add(required);
                facts["migrationHistory"].AsArray().Add(new JsonObject
                {
                    ["id"] = "20261229130000_ProductStock",
                    ["version"] = "10.0.13"
                });
            }
        }
        return facts;
    }
}
