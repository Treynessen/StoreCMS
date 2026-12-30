using System;
using System.Collections.Generic;
using System.Linq;

namespace Treynessen.Database.Backup;

internal static class BackupSchema
{
    internal const int CurrentVersion = 2;
    internal const string CurrentProfile = "E21";
    internal const string ProductsTable = "ProductPages";
    internal const int LegacyTableCount = 13;
    internal const string ProductBlockTable = "ProductBlock";
    internal const string FeedsTable = "Feeds";
    internal enum Kind { Integer, BigInt, Boolean, Text, LocalTime, UtcTime }

    internal sealed record Column(string Name, Kind Type)
    {
        internal string Projection => Type is Kind.LocalTime or Kind.UtcTime
            ? $"CASE WHEN pg_catalog.isfinite({Quote(Name)}) THEN {Quote(Name)} END"
            : Quote(Name);
    }

    internal sealed record Table(string Name, Column[] Columns)
    {
        internal bool HasSequence => Name is not ("SecurityInstallation" or ProductBlockTable);
        internal string SelectRows => $"SELECT {string.Join(", ", Columns.Select(c => c.Projection))} " +
            $"FROM public.{Quote(Name)} ORDER BY \"ID\"";
        internal string SelectSequence => $"SELECT last_value, is_called FROM public.{Quote(Name + "_ID_seq")}";
    }

    private static readonly Column[] PageFields =
    [
        Integer("RequestPathHash"), Text("Title"), Text("PageName"), Text("Alias"), Text("RequestPath"),
        Text("BreadcrumbsHtml"), Integer("TemplateId"), Text("Content"), Boolean("Published"),
        Text("PageDescription"), Text("PageKeywords"), Boolean("IsIndex"), Boolean("IsFollow")
    ];

    internal static IReadOnlyList<Table> Tables { get; } = Array.AsReadOnly<Table>(
    [
        WithId("Chunks", Text("Name"), Text("TemplateSource"), Text("TemplatePath")),
        WithId("Templates", Text("Name"), Text("TemplateSource"), Text("TemplatePath")),
        WithId("Redirections", Integer("RequestPathHash"), Text("RequestPath"), Text("RedirectionPath")),
        WithId("SynonymsForStrings", Text("String"), Text("Synonym")),
        WithId("UserTypes", Text("Name"), Integer("AccessLevel")),
        WithId("Visitors", Text("IPAdress"), Integer("IPStringHash"), LocalTime("FirstVisit"), LocalTime("LastVisit")),
        WithId("Users", Text("Login"), Text("Password"), Boolean("RequirePasswordChange"), Text("Email"),
            BigInt("IdleTime"), Integer("UserTypeID")),
        WithId("UsualPages", [Integer("PreviousPageID"), .. PageFields]),
        WithId("CategoryPages", [BigInt("ProductsCount"), Integer("PreviousPageID"),
            Integer("LastProductTemplateID"), .. PageFields]),
        WithId(ProductsTable, [BigInt("Price"), BigInt("OldPrice"), Text("Barcode"), Text("ShortDescription"),
            Boolean("SpecialProduct"), LocalTime("LastUpdate"), Integer("PreviousPageID"), .. PageFields,
            Text("Article"), Boolean("InStock")]),
        WithId("VisitedPages", Integer("VisitorId"), Integer("VisitedPageId"), Integer("PageType")),
        WithId("AdminPanelLogs", Integer("UserId"), LocalTime("Time"), Text("Info")),
        WithId("SecurityInstallation", Integer("SchemaVersion"), new("InitializedUtc", Kind.UtcTime),
            Boolean("LegacyPasswordResetCompleted"), Integer("SystemUserId"), Integer("SystemUserTypeId")),
        WithId(ProductBlockTable, Text("TemplateSource")),
        WithId(FeedsTable, Text("Name"), Text("Extension"), Text("TemplateSource"))
    ]);

    internal static Table ForProfile(Table table, bool hasArticle, bool hasStock) =>
        table.Name != ProductsTable || hasStock ? table :
            table with { Columns = table.Columns[..^(hasArticle ? 1 : 2)] };

    private static Table WithId(string name, params Column[] fields) => new(name, [Integer("ID"), .. fields]);
    private static Column Integer(string name) => new(name, Kind.Integer);
    private static Column BigInt(string name) => new(name, Kind.BigInt);
    private static Column Boolean(string name) => new(name, Kind.Boolean);
    private static Column Text(string name) => new(name, Kind.Text);
    private static Column LocalTime(string name) => new(name, Kind.LocalTime);
    private static string Quote(string identifier) => "\"" + identifier + "\"";
}
