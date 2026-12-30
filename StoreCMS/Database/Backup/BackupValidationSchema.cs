using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Treynessen.Security.Installation;

namespace Treynessen.Database.Backup;

internal static class BackupValidationSchema
{
    internal sealed record Reference(int Column, int Table);
    internal sealed record Table(BackupSchema.Table Projection, bool[] Required, Reference[] References, int[] UniqueTextColumns);

    private static readonly JsonObject Facts = InstallationManifest.LoadFacts(automatic: true, feeds: true, stock: true);
    internal static readonly (string Id, string Version)[] Migrations = Facts["migrationHistory"].AsArray()
        .Select(row => ((string)row["id"], (string)row["version"])).ToArray();
    internal static readonly (string Id, string Version)[] FeedMigrations = InstallationManifest.LoadFacts(automatic: true, feeds: true)
        ["migrationHistory"].AsArray().Select(row => ((string)row["id"], (string)row["version"])).ToArray();
    internal static readonly (string Id, string Version)[] ProductArticleMigrations = InstallationManifest.LoadFacts(automatic: true)
        ["migrationHistory"].AsArray().Select(row => ((string)row["id"], (string)row["version"])).ToArray();
    internal static readonly (string Id, string Version)[] PublicTemplateMigrations = InstallationManifest.LoadFacts(automatic: true, productArticle: false)
        ["migrationHistory"].AsArray().Select(row => ((string)row["id"], (string)row["version"])).ToArray();
    internal static readonly (string Id, string Version)[] LegacyMigrations = InstallationManifest.LoadFacts(automatic: true, publicTemplates: false)
        ["migrationHistory"].AsArray().Select(row => ((string)row["id"], (string)row["version"])).ToArray();
    internal static readonly Table[] Tables = BackupSchema.Tables.Select(Build).ToArray();

    internal static int TableIndex(string name) =>
        Enumerable.Range(0, BackupSchema.Tables.Count).Single(index => BackupSchema.Tables[index].Name == name);

    private static Table Build(BackupSchema.Table table)
    {
        int Ordinal(string name) => Enumerable.Range(0, table.Columns.Length).Single(i => table.Columns[i].Name == name);
        var required = new bool[table.Columns.Length];
        foreach (var column in Rows("columns", table.Name))
            required[Ordinal((string)column["column"])] = (bool)column["notNull"];

        var references = Rows("constraints", table.Name).Where(row => (string)row["kind"] == "f").Select(row =>
        {
            if ((string)row["principalSchema"] != "public" || (string)row["principalColumns"].AsArray().Single() != "ID")
                throw new InvalidOperationException("Внешний ключ отсутствует в контракте проверки E17.");
            return new Reference(Ordinal((string)row["columns"].AsArray().Single()), TableIndex((string)row["principal"]));
        }).ToArray();

        int[] unique = Rows("indexes", table.Name).Where(row => (bool)row["unique"] && !(bool)row["primary"])
            .SelectMany(row => row["columns"].AsArray().Select(column => Ordinal((string)column))).ToArray();
        return new Table(table, required, references, unique);
    }

    private static IEnumerable<JsonNode> Rows(string section, string table) =>
        Facts[section].AsArray().Where(row => (string)row["table"] == table);
}
