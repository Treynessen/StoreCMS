using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Treynessen.AdminPanelTypes;
using Treynessen.Database;
using Treynessen.Database.Backup;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using Treynessen.Hosting;
using Treynessen.Security;
using Treynessen.Security.Installation.Automatic;
using Treynessen.Security.Installation.Bootstrap;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class Stage3Checks
{
    private const string Block = """<div style="width:150px;height:115px">[#card]</div>""";
    private const string Password = "OnlySyntheticStage3Fixture!";

    internal static async Task RunAsync(string clusterPath, string? approvedJson = null)
    {
        string cluster = Path.GetFullPath(clusterPath);
        var pid = File.ReadLines(Path.Combine(cluster, "postmaster.pid")).Take(6).ToArray();
        Check(pid.Length == 6 && Path.GetFullPath(pid[1]) == cluster && pid[5] == "127.0.0.1"
            && int.TryParse(pid[3], out int reportedPort) && reportedPort >= 50000, "граница тестового кластера");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(pid[3]), Database = "postgres", Username = "storecms_stage3",
            Pooling = false, Timeout = 3, CommandTimeout = 12, IncludeErrorDetail = false
        };
        Check(Path.GetFullPath((string)(await Sql(settings.ConnectionString, "SHOW data_directory"))!) == cluster,
            "сервер использует только выделенный тестовый каталог");
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string testRoot = Path.Combine(Path.GetDirectoryName(cluster)!, "check-" + suffix);
        Directory.CreateDirectory(testRoot);
        settings.Database = "storecms_stage3_fresh_" + suffix;
        string fresh = settings.ConnectionString;
        await Install(fresh, expected: "InstallationCompleted");
        using (var db = Db(fresh))
        {
            var admin = await db.Users.Include(user => user.UserType).SingleAsync();
            Check(admin.Login == "admin" && (int)admin.UserType.AccessLevel == 5 && admin.RequirePasswordChange
                && SecurityFunctions.VerifyPassword(admin, "admin"), "пустая БД, admin/admin, обязательная смена пароля");
            Check(!await db.ProductBlocks.AnyAsync(), "пустая БД без вымышленного исходника");
        }

        settings.Database = "storecms_stage3_upgrade_" + suffix;
        string upgraded = settings.ConnectionString;
        int adminId = await ProductArticleChecks.CreateLegacySchemaAsync(upgraded, Password, withPublicTemplates: false);
        await Seed(upgraded);
        var refused = await AutomaticPostgreSqlInstallation.RunAsync(upgraded, InitialInstallationPermission.AllowInitialInstallation);
        Check(!refused.CanStart && refused.DiagnosticCode == "PublicTemplateUpgradeRejected"
            && await Sql(upgraded, """SELECT pg_catalog.to_regclass('public."ProductBlock"') IS NULL""") is true,
            "обновление E17 без нужного исходника отклонено, DDL откатился");
        await Install(upgraded, expected: "InstallationPreserved", () => Block);
        var maintenance = new DatabaseMaintenance();
        var catalog = new PublicTemplateCatalog(maintenance);
        await catalog.LoadAsync(upgraded, default);
        var migrated = catalog.Current;
        Check(migrated.ProductBlockSource == Block && migrated.Templates.Single().Id == 1
            && migrated.Chunks.Single().Id == 1 && await PageLink(upgraded) == 1,
            "E17 → E19, исходники, идентификаторы и связь сохранены");
        await Install(upgraded, expected: "InstallationPreserved", () => throw new CheckFailed("повторный запуск читает файл"));
        var requestContext = new DefaultHttpContext();
        var middleware = new DatabaseMaintenanceMiddleware(context =>
        {
            var pinned = context.Features.Get<PublicTemplateSnapshot>()!;
            var request = new PublicTemplateRequest(context, null!, [new ProductPage { PageName = "Card" }]);
            using var output = new StringWriter();
            PublicTemplateRenderer.Render(pinned.Views[1], pinned.Set,
                new PublicTemplateContext(null, "", TimeProvider.System, HtmlEncoder.Default, request), output);
            Check(output.ToString().Contains("width:150px;height:115px", StringComparison.Ordinal)
                && output.ToString().Contains("Card", StringComparison.Ordinal),
                "медиазона 150×115 в синтетическом DSL через снимок без соединения с PostgreSQL");
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(requestContext, maintenance, catalog);
        await ChangeBlock(catalog, maintenance, upgraded, Block + "<span>updated</span>");
        await ChangeBlock(catalog, maintenance, upgraded, Block);
        var beforeChunk = catalog.Current;

        string shadow = Path.Combine(testRoot, "card.cshtml");
        File.WriteAllBytes(shadow, [0xef, 0xbb, 0xbf, 65, 13, 10]);
        using (var db = Db(upgraded))
        using (var admission = maintenance.TryEnter()!)
        {
            var context = new DefaultHttpContext();
            context.Features.Set(admission);
            context.Features.Set(catalog.Current);
            var outcome = await catalog.EditAsync(db, context, upgraded, () =>
            {
                var chunk = db.Chunks.Single();
                chunk.TemplateSource = "<span>[Product:Name]</span>";
                PublicTemplateEdit.Validate(context, chunk);
                db.SaveChanges();
                return new OkResult();
            });
            Check(Status(outcome) == 200 && !ReferenceEquals(catalog.Current, beforeChunk)
                && ReferenceEquals(context.Features.Get<PublicTemplateSnapshot>(), beforeChunk)
                && beforeChunk.Chunks[0].Source != catalog.Current.Chunks[0].Source, "редактирование и версия снимка в пределах запроса");
        }

        var edited = catalog.Current;
        await RejectedEdit(catalog, maintenance, upgraded, (db, context) =>
        {
            var chunk = db.Chunks.Single();
            chunk.TemplateSource = "[#card]";
            PublicTemplateEdit.Validate(context, chunk);
            throw new CheckFailed("цикл прошёл проверку");
        }, 422);
        await RejectedEdit(catalog, maintenance, upgraded, (db, context) =>
        {
            var chunk = db.Chunks.Single();
            chunk.TemplateSource = "<image>";
            PublicTemplateEdit.Validate(context, chunk);
            throw new CheckFailed("повреждённая конструкция прошла проверку");
        }, 422);
        await RejectedEdit(catalog, maintenance, upgraded, (db, context) =>
        {
            var chunk = db.Chunks.Single();
            chunk.TemplateSource = "тест отката";
            db.SaveChanges();
            throw new IOException("Синтетический отказ перед COMMIT.");
        }, 503);
        var reloaded = new PublicTemplateCatalog(new DatabaseMaintenance());
        await reloaded.LoadAsync(upgraded, default);
        Check(ReferenceEquals(edited, catalog.Current) && edited.SameData(reloaded.Current)
            && File.ReadAllBytes(shadow).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf, 65, 13, 10 }),
            "ошибки DSL, цикл и отказ перед COMMIT не меняют БД, снимок и прежние байты Razor");

        await CheckEditors(catalog, maintenance, upgraded, testRoot);
        Check(catalog.Current.SameData(edited), "после CRUD сохранены посторонние исходники и их идентификаторы");

        byte[] current;
        var exporter = new DatabaseBackupExporter(upgraded, testRoot, NullLogger<DatabaseBackupExporter>.Instance);
        using (var dump = await exporter.ExportAsync())
        using (var bytes = new MemoryStream())
        {
            await dump.Content.CopyToAsync(bytes);
            current = bytes.ToArray();
        }
        byte[] legacy = Rewrite(current, payload =>
        {
            payload["formatVersion"] = 1;
            var schema = payload["schema"]!.AsObject();
            schema["profile"] = "E17";
            schema["migrations"]!.AsArray().RemoveAt(4);
            schema["migrations"]!.AsArray().RemoveAt(3);
            payload["tables"]!.AsObject().Remove("ProductBlock");
        });
        Check(await ExecuteRestore(upgraded, testRoot, legacy, adminId, "wrong", null) == DatabaseRestoreStatus.Forbidden,
            "v1 не обходит пароль владельца копии");
        Check(await ExecuteRestore(upgraded, testRoot, legacy, adminId, Password, null) == DatabaseRestoreStatus.ProductBlockRequired,
            "v1 требует подлинный исходник");
        Check(await ExecuteRestore(upgraded, testRoot, legacy, adminId, Password, "[#card][ProductList]") ==
            DatabaseRestoreStatus.InvalidPublicTemplates, "v1 с рекурсивным товарным блоком отклонён");
        Check(await ExecuteRestore(upgraded, testRoot, legacy, adminId, Password, Block) == DatabaseRestoreStatus.Restored,
            "санкционированное восстановление v1 с явно переданным исходником");
        await reloaded.LoadAsync(upgraded, default);
        Check(edited.SameData(reloaded.Current) && await PageLink(upgraded) == 1, "после v1 профиль E19 и исходные связи");

        var tampered = current.ToArray();
        tampered[^8] = tampered[^8] == (byte)'0' ? (byte)'1' : (byte)'0';
        using (var rejected = await new DatabaseBackupValidator(testRoot).ValidateAsync(new MemoryStream(tampered)))
            Check(!rejected.Success && rejected.Error.Code == BackupValidationIssue.Integrity, "контрольная сумма v2");
        byte[] badLink = Rewrite(current, payload =>
            payload["tables"]!["UsualPages"]!["rows"]![0]!["TemplateId"] = 99999);
        using (var rejected = await new DatabaseBackupValidator(testRoot).ValidateAsync(new MemoryStream(badLink)))
            Check(!rejected.Success && rejected.Error.Code == BackupValidationIssue.ForeignKey, "проверка ссылок v2");
        byte[] badDsl = Rewrite(current, payload =>
            payload["tables"]!["Chunks"]!["rows"]![0]!["TemplateSource"] = "[#card]");
        Check(await ExecuteRestore(upgraded, testRoot, badDsl, adminId, Password, null) ==
            DatabaseRestoreStatus.InvalidPublicTemplates, "восстановление v2 с циклом откатывается");
        await Sql(upgraded, """UPDATE public."ProductBlock" SET "TemplateSource"='состояние перед восстановлением'""");
        Check(await ExecuteRestore(upgraded, testRoot, current, adminId, Password, null,
            (_, _) => throw new IOException("Синтетический отказ до COMMIT.")) == DatabaseRestoreStatus.RolledBack,
            "неподтверждённая фиксация v2, PostgreSQL подтвердил откат");
        await reloaded.LoadAsync(upgraded, default);
        Check(reloaded.Current.ProductBlockSource == "состояние перед восстановлением" && await PageLink(upgraded) == 1,
            "после отката сохранены исходник и связи");
        Check(await ExecuteRestore(upgraded, testRoot, current, adminId, Password, null, async (transaction, token) =>
            {
                await transaction.CommitAsync(token);
                throw new IOException("Синтетический обрыв после COMMIT.");
            }) == DatabaseRestoreStatus.Restored, "фиксация v2 подтверждена новым соединением после обрыва");
        await reloaded.LoadAsync(upgraded, default);
        Check(edited.SameData(reloaded.Current) && await PageLink(upgraded) == 1,
            "новый запуск читает восстановленную версию без файловой копии");

        byte[] legacyWithoutProductList = Rewrite(legacy, payload =>
            payload["tables"]!["Templates"]!["rows"]![0]!["TemplateSource"] = "<main>Каталог без списка</main>");
        Check(await ExecuteRestore(upgraded, testRoot, legacyWithoutProductList, adminId, Password, null)
            == DatabaseRestoreStatus.Restored, "v1 без списка товаров восстанавливается без подставного блока");
        await reloaded.LoadAsync(upgraded, default);
        Check(reloaded.Current.ProductBlockSource == null && await PageLink(upgraded) == 1,
            "в БД нет подставной строки, связь сохранена");

        if (approvedJson != null) await CheckApproved(approvedJson, testRoot, fresh);
    }

    private static async Task CheckApproved(string file, string testRoot, string connection)
    {
        await using var input = File.OpenRead(file);
        string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input));
        Check(digest == "e3074047579836e20b97ceb36c1ef2ef3f77013f2a9d7faaff1ba8bf5abfe705", "контрольная сумма принятого JSON");
        input.Position = 0;
        using var verified = await new DatabaseBackupValidator(testRoot).ValidateAsync(input);
        Check(verified.Success && verified.FormatVersion == 1 && verified.RowCount == 1988, "структура, связи и целостность принятого JSON");
        using var rows = new BackupRestoreRows(verified.File);
        using var db = Db(connection);
        foreach (string name in new[] { "Templates", "Chunks" })
        {
            int index = BackupValidationSchema.TableIndex(name);
            int offset = rows.Start(index);
            int count = 0;
            while (rows.Read(BackupSchema.Tables[index], ref offset) is { } row)
            {
                var source = row[2] as string;
                _ = PublicTemplateParser.Parse(source);
                if (name == "Chunks") db.Chunks.Add(new Chunk { ID = (int)row[0], Name = (string)row[1],
                    TemplateSource = source, TemplatePath = (string)row[3] });
                else db.Templates.Add(new Template { ID = (int)row[0], Name = (string)row[1],
                    TemplateSource = source, TemplatePath = (string)row[3] });
                count++;
            }
            Check(count == (name == "Templates" ? 11 : 19), name + " принятого JSON");
        }
        await db.SaveChangesAsync();
        var catalog = new PublicTemplateCatalog(new DatabaseMaintenance());
        try { await catalog.LoadAsync(connection, default); }
        catch (PublicTemplateException)
        {
            Check(await db.Templates.CountAsync() == 11 && await db.Chunks.CountAsync() == 19,
                "DSL принятого JSON проверен на изолированной БД, без файла блока снимок отклонён");
            return;
        }
        throw new CheckFailed("снимок принятого JSON не потребовал исходник блока");
    }

    internal static async Task<DatabaseRestoreStatus> ExecuteRestore(string connection, string root, byte[] input, int user,
        string password, string? block, Func<NpgsqlTransaction, CancellationToken, Task>? commit = null)
    {
        string scope = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scope);
        var lifetime = new TestLifetime();
        var restart = new EngineRestart(true, lifetime);
        var maintenance = new DatabaseMaintenance();
        var restore = new DatabaseRestoreService(maintenance, restart, scope, () => connection, lifetime, commit);
        using var validated = await new DatabaseBackupValidator(scope).ValidateAsync(new MemoryStream(input));
        if (!validated.Success) throw new CheckFailed("валидация синтетической копии: " + validated.Error.Code);
        Action? stop = null;
        var result = await restore.RestoreAsync(validated.File, user, password, callback => stop = callback, legacyProductBlock: block);
        if (result.Status is DatabaseRestoreStatus.Restored or DatabaseRestoreStatus.RolledBack or DatabaseRestoreStatus.InvalidPublicTemplates)
        {
            Check(result.SafetyId.HasValue, "создана страховочная копия");
            await using var safety = restore.OpenSafety(result.SafetyId!.Value);
            Check(safety.Length > 0, "страховочная копия доступна");
        }
        if (result.Status == DatabaseRestoreStatus.Restored)
        {
            validated.Dispose();
            using var denied = maintenance.TryEnter();
            Check(denied == null && stop != null, "запросы закрыты до остановки старого процесса");
            stop!();
            Check(lifetime.ApplicationStopping.IsCancellationRequested, "вызвана остановка старого процесса");
            var nextLifetime = new TestLifetime();
            var nextWorker = new DatabaseRestoreService(new DatabaseMaintenance(), new EngineRestart(true, nextLifetime),
                scope, () => connection, nextLifetime);
            Check(await nextWorker.RecoverBeforeStartupAsync(), "проверка перед повторным запуском");
        }
        if (result.Status is DatabaseRestoreStatus.DatabaseFailed or DatabaseRestoreStatus.Incompatible)
            throw new CheckFailed($"восстановление: {result.Status}/{result.SqlState}");
        return result.Status;
    }

    private static async Task CheckEditors(PublicTemplateCatalog catalog, DatabaseMaintenance maintenance, string connection,
        string contentRoot)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = contentRoot });
        await using var application = builder.Build();
        var chunk = new TemplateModel { Name = "preview", TemplateSource = "<b>preview</b>" };
        var template = new TemplateModel { Name = "preview", TemplateSource = "[#preview]" };

        async Task Edit(Func<CMSDatabase, HttpContext, IActionResult> action, int expected)
        {
            using var db = Db(connection);
            using var admission = maintenance.TryEnter()!;
            var context = new DefaultHttpContext { RequestServices = application.Services };
            context.Features.Set(admission);
            Check(Status(await catalog.EditAsync(db, context, connection, () => action(db, context))) == expected,
                "штатный редактор шаблона или чанка, код " + expected);
        }

        await Edit((db, context) =>
        {
            DatabaseInteraction.AddChunk(db, chunk, context, out bool ok);
            return new StatusCodeResult(ok ? 201 : 422);
        }, 201);
        await Edit((db, context) =>
        {
            DatabaseInteraction.AddTemplate(db, template, context, out bool ok);
            return new StatusCodeResult(ok ? 201 : 422);
        }, 201);
        string view = Path.Combine(contentRoot, "Views", "Chunks", "preview.cshtml");
        Directory.CreateDirectory(Path.GetDirectoryName(view)!);
        byte[] original = [0xef, 0xbb, 0xbf, 65];
        File.WriteAllBytes(view, original);
        await Edit((db, context) =>
        {
            DatabaseInteraction.EditChunk(db, chunk.ID, new TemplateModel { Name = "preview", TemplateSource = "[#preview]" },
                context, out _);
            throw new CheckFailed("штатный редактор принял цикл");
        }, 422);
        Check(original.SequenceEqual(File.ReadAllBytes(view)), "отклонённый цикл сохраняет опубликованный Razor");
        await Edit((db, context) =>
        {
            DatabaseInteraction.EditChunk(db, chunk.ID, new TemplateModel { Name = "preview", TemplateSource = "<i>preview</i>" },
                context, out bool ok);
            return new StatusCodeResult(ok ? 200 : 422);
        }, 200);
        Check(catalog.Current.Chunks.Any(row => row.Id == chunk.ID && row.Source == "<i>preview</i>")
            && File.ReadAllBytes(view).SequenceEqual(original), "чанк опубликован в БД и снимке без перезаписи Razor");
        await Edit((db, context) =>
        {
            DatabaseInteraction.DeleteTemplate(db, template.ID, context, out bool ok);
            return new StatusCodeResult(ok ? 200 : 422);
        }, 200);
        await Edit((db, context) =>
        {
            DatabaseInteraction.DeleteChunk(db, chunk.ID, context, out bool ok);
            return new StatusCodeResult(ok ? 200 : 422);
        }, 200);
        Check(File.ReadAllBytes(view).SequenceEqual(original) && !catalog.Current.Views.ContainsKey(template.ID), "удаление отражено в снимке, прежний файл сохранён");
    }

    private static async Task ChangeBlock(PublicTemplateCatalog catalog, DatabaseMaintenance maintenance, string connection,
        string source)
    {
        using var db = Db(connection);
        using var admission = maintenance.TryEnter()!;
        var context = new DefaultHttpContext();
        context.Features.Set(admission);
        var before = catalog.Current;
        var response = await catalog.EditAsync(db, context, connection, () =>
        {
            PublicTemplateEdit.ValidateProductBlock(context, source);
            db.ProductBlocks.Single().TemplateSource = source;
            db.SaveChanges();
            return new OkResult();
        });
        Check(Status(response) == 200 && catalog.Current.ProductBlockSource == source
            && before.ProductBlockSource != catalog.Current.ProductBlockSource,
            "товарный блок изменён в PostgreSQL и опубликован в новом снимке");
    }

    private static async Task RejectedEdit(PublicTemplateCatalog catalog, DatabaseMaintenance maintenance, string connection,
        Func<CMSDatabase, HttpContext, IActionResult> action, int expected)
    {
        using var db = Db(connection);
        using var admission = maintenance.TryEnter()!;
        var context = new DefaultHttpContext();
        context.Features.Set(admission);
        Check(Status(await catalog.EditAsync(db, context, connection, () => action(db, context))) == expected,
            "ожидаемый код ошибки редактирования " + expected);
    }

    private static int? Status(IActionResult result) => (result as IStatusCodeActionResult)?.StatusCode;

    internal static async Task Install(string connection, string expected, Func<string>? legacy = null)
    {
        var result = await AutomaticPostgreSqlInstallation.RunAsync(connection, InitialInstallationPermission.AllowInitialInstallation,
            readLegacyProductBlock: legacy);
        if (!result.CanStart || result.Code != expected)
            throw new CheckFailed($"установка: {result.Code}/{result.DiagnosticCode}");
    }

    private static async Task<int> Seed(string connection)
    {
        using var db = Db(connection);
        var admin = await db.Users.SingleAsync();
        admin.Password = SecurityFunctions.GetPasswordHash(Password);
        admin.RequirePasswordChange = false;
        var template = new Template { Name = "catalog", TemplatePath = "~/Views/Templates/catalog.cshtml",
            TemplateSource = "[ProductList]" };
        db.Templates.Add(template);
        db.Chunks.Add(new Chunk { Name = "card", TemplatePath = "~/Views/Chunks/card.cshtml", TemplateSource = "[Product:Name]" });
        db.UsualPages.Add(new UsualPage { PageName = "Каталог", Alias = "catalog", Title = "Проверка", RequestPath = "/catalog",
            RequestPathHash = 100, Template = template, Published = true });
        await db.SaveChangesAsync();
        return admin.ID;
    }

    private static CMSDatabase Db(string connection) => new(new DbContextOptionsBuilder<CMSDatabase>().UseNpgsql(connection).Options);

    private static async Task<int?> PageLink(string connection)
    {
        using var db = Db(connection);
        return (await db.UsualPages.SingleAsync()).TemplateId;
    }

    internal static byte[] Rewrite(byte[] source, Action<JsonObject> change)
    {
        var payload = JsonNode.Parse(source)!["payload"]!.AsObject();
        change(payload);
        string serialized = payload.ToJsonString();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
        return Encoding.UTF8.GetBytes($$$"""{"payload":{{{serialized}}},"integrity":{"algorithm":"SHA-256","value":"{{{hash}}}"}}""");
    }

    private static async Task<object?> Sql(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new CheckFailed(label);
        Console.WriteLine("PASS " + label);
    }

    internal sealed class CheckFailed(string message) : Exception(message);

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => new(canceled: true);
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }
}
