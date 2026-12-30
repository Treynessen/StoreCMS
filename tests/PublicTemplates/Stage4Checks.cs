using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Backup;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using Treynessen.Hosting;
using Treynessen.Security;
using Treynessen.Security.Installation.Automatic;
using Treynessen.Security.Installation.Bootstrap;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class Stage4Checks
{
    private const string OriginalHash = "e3074047579836e20b97ceb36c1ef2ef3f77013f2a9d7faaff1ba8bf5abfe705";
    private const string AdminPath = "/stage4-control";

    internal static async Task RunAsync(string clusterPath, string original, string site, string configTemplate)
    {
        await using var originalStream = File.OpenRead(original);
        Check(Convert.ToHexStringLower(await SHA256.HashDataAsync(originalStream)) == OriginalHash, "SHA-256 принятого оригинала");
        originalStream.Position = 0;
        var cluster = Path.GetFullPath(clusterPath);
        var pid = File.ReadLines(Path.Combine(cluster, "postmaster.pid")).Take(6).ToArray();
        Check(pid.Length == 6 && Path.GetFullPath(pid[1]) == cluster && pid[5] == "127.0.0.1"
            && pid[3] == "55673", "выделенный кластер PostgreSQL");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(pid[3]), Database = "postgres", Username = "storecms_stage3",
            Pooling = false, Timeout = 4, CommandTimeout = 30, IncludeErrorDetail = false
        };
        await using (var probe = new NpgsqlConnection(settings.ConnectionString))
        {
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand("SHOW data_directory", probe);
            Check(Path.GetFullPath((string)(await command.ExecuteScalarAsync())!) == cluster, "граница реального импорта");
        }

        string id = Guid.NewGuid().ToString("N")[..10];
        string work = Path.Combine(Path.GetDirectoryName(cluster)!, "stage4-check-" + id);
        Directory.CreateDirectory(work);
        string block = File.ReadAllText(Path.Combine(site, "Settings", "product_block.template"));
        string source = await Install("source");
        using (var copy = await new DatabaseBackupValidator(work).ValidateAsync(originalStream))
        {
            Check(copy.Success && copy.FormatVersion == 1 && copy.RowCount == 1988, "структура, SHA-256 и ссылки JSON v1");
            await ImportVerifiedFixture(source, copy.File, block, work);
        }
        originalStream.Position = 0;
        Check(Convert.ToHexStringLower(await SHA256.HashDataAsync(originalStream)) == OriginalHash, "оригинал после импорта побайтно прежний");

        var snapshotter = new PublicTemplateCatalog(new DatabaseMaintenance());
        await snapshotter.LoadAsync(source, default);
        var expected = snapshotter.Current;
        Check(expected.Templates.Length == 11 && expected.Chunks.Length == 19 && expected.ProductBlockSource == block,
            "в E18 сохранены 11 шаблонов, 19 чанков и актуальный товарный блок");
        await SiteRazorComparison.RunAsync(source, site, expected);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        int sourceAdmin;
        using (var db = Db(source))
        {
            sourceAdmin = (await db.SecurityInstallation.SingleAsync()).SystemUserId!.Value;
            var admin = await db.Users.FindAsync(sourceAdmin);
            admin!.Password = SecurityFunctions.GetPasswordHash(password);
            admin.RequirePasswordChange = false;
            await db.SaveChangesAsync();
        }

        string target = await Install("target");
        int targetAdmin;
        using (var db = Db(target))
        {
            var admin = await db.Users.SingleAsync();
            targetAdmin = admin.ID;
            Check(admin.Login == "admin" && admin.RequirePasswordChange && SecurityFunctions.VerifyPassword(admin,"admin"),
                "чистая установка admin/admin и обязательная смена пароля");
        }
        await CheckHttp(target, Path.Combine(work, "first-start"), configTemplate, null, password);
        using (var db = Db(target))
            Check(!(await db.Users.SingleAsync()).RequirePasswordChange, "первый пароль сменён через административный HTTP");

        var lifetime = new TestLifetime();
        var maintenance = new DatabaseMaintenance();
        var restore = new DatabaseRestoreService(maintenance, new EngineRestart(true, lifetime), work, () => target, lifetime);
        var exporter = new DatabaseBackupExporter(source, work, NullLogger<DatabaseBackupExporter>.Instance);
        using (var export = await exporter.ExportAsync())
        using (var copy = await new DatabaseBackupValidator(work).ValidateAsync(export.Content))
        {
            Check(copy.Success && copy.FormatVersion == 2, "реальная структура сайта экспортирована в JSON v2");
            Action? stop = null;
            var result = await restore.RestoreAsync(copy.File, targetAdmin, password, callback => stop = callback,
                crossInstallationConfirmed: true);
            Check(result.Status == DatabaseRestoreStatus.Restored && result.SafetyId.HasValue && stop != null,
                "штатное авторизованное восстановление JSON v2 на чистую E18 (" + result.Status + ")");
            copy.Dispose();
            stop!();
            Check(lifetime.ApplicationStopping.IsCancellationRequested, "назначен управляемый перезапуск после восстановления");
        }

        await snapshotter.LoadAsync(target, default);
        Check(snapshotter.Current.SameData(expected), "восстановленный снимок совпадает с исходниками и блоком");
        await CheckHttp(target, Path.Combine(work, "restored"), configTemplate, expected, null, password);
        await CheckLegacyProjection(target, expected, work);

        async Task<string> Install(string label)
        {
            settings.Database = "storecms_stage4_" + label + "_" + id;
            string connection = settings.ConnectionString;
            var setup = await AutomaticPostgreSqlInstallation.RunAsync(connection, InitialInstallationPermission.AllowInitialInstallation);
            Check(setup.CanStart && setup.Code == "InstallationCompleted", "создана отдельная E18 (" + label + ")");
            return connection;
        }
    }

    private static async Task CheckLegacyProjection(string target, PublicTemplateSnapshot snapshot, string work)
    {
        int visits;
        using (var db = Db(target))
            visits = await db.VisitedPages.CountAsync();
        var exporter = new DatabaseBackupExporter(target, work, NullLogger<DatabaseBackupExporter>.Instance);
        using var export = await exporter.ExportAsync();
        using var verified = await new DatabaseBackupValidator(work).ValidateAsync(export.Content);
        Check(verified.Success && verified.FormatVersion == 2, "копия E18 после новых посещений перед проверкой обратной проекции");
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var database = new RestoreDatabase(connection, transaction);
        await database.LockAsync(default);
        await database.CheckProfileAsync(default);
        await using (var sql = new NpgsqlCommand("""
            DROP TABLE public."ProductBlock";
            ALTER TABLE public."ProductPages" DROP COLUMN "Article";
            DELETE FROM public."__EFMigrationsHistory"
            WHERE "MigrationId" IN ('20261228120000_PublicTemplates','20261228130000_ProductArticle');
            """, connection, transaction))
            await sql.ExecuteNonQueryAsync();
        await database.LockAsync(default, allowLegacy: true);
        await database.CheckProfileAsync(default);
        await using (var sql = new NpgsqlCommand("""SELECT count(*) FROM public."VisitedPages" """, connection, transaction))
            Check((long)(await sql.ExecuteScalarAsync())! == visits, "новые посещения сохранены в обратной проекции E17");
        await transaction.RollbackAsync();
        var catalog = new PublicTemplateCatalog(new DatabaseMaintenance());
        await catalog.LoadAsync(target, default);
        Check(snapshot.SameData(catalog.Current), "обратная проекция проверена в транзакции, экземпляр оставлен на E18");
    }

    private static async Task ImportVerifiedFixture(string connectionString, ValidatedDatabaseBackup backup,
        string productBlock, string work)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var rows = new BackupRestoreRows(backup, productBlock);
        var database = new RestoreDatabase(connection, transaction);
        await database.LockAsync(default);
        var (catalog, data) = await database.CheckProfileAsync(default);
        await database.LockSequencesAsync(default);
        var plan = await database.PlanSequencesAsync(backup.Layout, default);
        await new RestoreFiles(work).CreateSafetyAsync(Guid.NewGuid(), connection, transaction, catalog, data, default);
        await database.ReplaceAsync(rows, plan, null, default);
        await database.VerifyValuesAsync(rows, default);
        var restored = await database.CheckProfileAsync(default);
        var marker = restored.Data.Markers.Single();
        Check(backup.Layout.Installation.Matches(marker.InitializedUtc, marker.SystemUserId, marker.SystemUserTypeId),
            "системная запись из принятого JSON подтверждена");
        await PublicTemplateSnapshot.ReadAsync(connection, transaction, default);
        await transaction.CommitAsync();
        Check(true, "JSON v1 побайтно сверен в транзакции E18 с актуальным блоком");
    }

    internal static async Task CheckHttp(string connection, string root, string template, PublicTemplateSnapshot? snapshot,
        string? initialPasswordReplacement, string? restoredAdminPassword = null, Func<HttpClient, string, Task>? check = null)
    {
        Directory.CreateDirectory(Path.Combine(root, "Settings"));
        Directory.CreateDirectory(Path.Combine(root, "Storage"));
        var config = JsonNode.Parse(await File.ReadAllTextAsync(template))!;
        config["DbSettings"]!["ConnectionString"] = connection;
        config["AdminPanelSettings"]!["Path"] = AdminPath.TrimStart('/');
        config["CategoryPageSettings"]!["NumberOfProductsOnPage"] = 2;
        config["PageNotFoundSettings"]!["PageNotFoundTemplateId"] = 4;
        config["SearchPageSettings"]!["SearchPageTemplateId"] = 6;
        await File.WriteAllTextAsync(Path.Combine(root, "Settings", "config.json"), config.ToJsonString());
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(20));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.UserKeySet);
        using var host = CmsStartup.CreateHostBuilder([])
            .UseContentRoot(root)
            .ConfigureWebHost(web => web.UseContentRoot(root).ConfigureKestrel(server =>
                server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate))))
            .Build();
        await CmsStartup.InitializeAsync(host.Services);
        await host.StartAsync();
        try
        {
            var address = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                    peer != null && peer.RawData.AsSpan().SequenceEqual(certificate.RawData)
            }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
            string login = await client.GetStringAsync(AdminPath);
            Check(login.Contains("login-form", StringComparison.Ordinal), "скомпилированный административный Razor отдаёт форму входа");
            if (check != null)
            {
                await check(client, login);
                return;
            }
            if (initialPasswordReplacement != null)
            {
                using var auth = await Post(client, login, new()
                {
                    ["pageID"] = ((int)AdminPanelPages.LoginForm).ToString(), ["Login"] = "admin", ["Password"] = "admin"
                });
                Check(auth.StatusCode == HttpStatusCode.OK, "HTTP-вход исходной учётной записи");
                string change = await client.GetStringAsync(AdminPath);
                Check(change.Contains("UserModel.CurrentPassword", StringComparison.Ordinal), "первый вход ограничен сменой пароля");
                using var changed = await Post(client, change, new()
                {
                    ["pageID"] = ((int)AdminPanelPages.ChangeInitialPassword).ToString(), ["UserModel.CurrentPassword"] = "admin",
                    ["UserModel.NewPassword"] = initialPasswordReplacement, ["UserModel.ConfirmPassword"] = initialPasswordReplacement
                });
                Check(changed.StatusCode == HttpStatusCode.Redirect, "обязательная смена пароля через HTTP");
                return;
            }

            using var db = Db(connection);
            var usual = await db.UsualPages.Where(p => p.Published && p.TemplateId == 3).Select(p => p.RequestPath).SingleAsync();
            var category = await db.CategoryPages.Where(p => p.Published && p.TemplateId == 1)
                .OrderByDescending(p => db.ProductPages.Count(x => x.Published && x.PreviousPageID == p.ID)).FirstAsync();
            var product = await db.ProductPages.Where(p => p.Published && p.PreviousPageID == category.ID && p.TemplateId == 5).OrderBy(p => p.ID).FirstAsync();
            string missing = "/stage4-missing-" + Guid.NewGuid().ToString("N");
            await ExpectHtml(client, usual, HttpStatusCode.OK, "главная");
            string listing = await ExpectHtml(client, category.RequestPath, HttpStatusCode.OK, "категория без фото");
            Check(listing.Contains("flex: 0 0 150px; height: 115px", StringComparison.Ordinal), "медиазона без файла изображения");
            string withQuery = category.RequestPath + "?page=2&test=stage4";
            string paginated = await ExpectHtml(client, withQuery, HttpStatusCode.OK, "пагинация");
            Check(paginated.Contains("test=stage4", StringComparison.Ordinal), "пагинация сохраняет параметры");
            await ExpectHtml(client, product.RequestPath, HttpStatusCode.OK, "страница товара");
            await ExpectHtml(client, "/search?search=" + Uri.EscapeDataString(product.PageName.Split(' ')[0]), HttpStatusCode.OK, "поиск");
            await ExpectHtml(client, missing, HttpStatusCode.NotFound, "шаблон HTTP 404");
            var redirect = await db.Redirections.AsNoTracking().FirstOrDefaultAsync();
            if (redirect != null)
            {
                using var response = await client.GetAsync(redirect.RequestPath);
                Check(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location != null, "публичное перенаправление");
            }
            var fixedSnapshot = host.Services.GetRequiredService<PublicTemplateCatalog>().Current;
            Check(snapshot != null && snapshot.SameData(fixedSnapshot), "обслуживание сайта стартовало со снимком из восстановления");
            Check(!Directory.Exists(Path.Combine(root,"Views","Templates")) && !Directory.Exists(Path.Combine(root,"Views","Chunks"))
                && !File.Exists(Path.Combine(root,"Settings","product_block.cshtml")), "HTTP без физических публичных CSHTML");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0)");
            int visits = await db.VisitedPages.CountAsync();
            await ExpectHtml(client, usual, HttpStatusCode.OK, "посещение");
            Check(await db.VisitedPages.CountAsync() > visits, "регистрация посещения сохранена");
            var elapsed = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                long start = Stopwatch.GetTimestamp();
                using var response = await client.GetAsync(category.RequestPath);
                CheckResponse(response, HttpStatusCode.OK, "ресурсная проверка");
                elapsed.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            elapsed.Sort();
            long memory = Process.GetCurrentProcess().WorkingSet64 / (1024*1024);
            Console.WriteLine(FormattableString.Invariant($"Ресурсы: 20 последовательных HTTPS; p50 {elapsed[9]:F1} мс; p95 {elapsed[18]:F1} мс; RSS процесса тестов {memory} МиБ."));
            await CheckAdminEdits(client, login, db, restoredAdminPassword!, host.Services.GetRequiredService<PublicTemplateCatalog>(), category.RequestPath);
        }
        finally { await host.StopAsync(); }
    }


    private static async Task CheckAdminEdits(HttpClient client, string loggedOut, CMSDatabase db, string password,
        PublicTemplateCatalog catalog, string categoryPath)
    {
        int system = (await db.SecurityInstallation.AsNoTracking().SingleAsync()).SystemUserId!.Value;
        string login = await db.Users.Where(u => u.ID == system).Select(u => u.Login).SingleAsync();
        using var auth = await Post(client, loggedOut,
            new() { ["pageID"] = ((int)AdminPanelPages.LoginForm).ToString(), ["Login"] = login, ["Password"] = password });
        CheckResponse(auth, HttpStatusCode.OK, "вход администратора после восстановления");
        string add = await client.GetStringAsync(AdminPath + "?pageID=" + (int)AdminPanelPages.AddChunk);
        var original = catalog.Current;
        foreach (bool chunk in new[] { true, false })
        {
            var addPage = chunk ? AdminPanelPages.AddChunk : AdminPanelPages.AddTemplate;
            var editPage = chunk ? AdminPanelPages.EditChunk : AdminPanelPages.EditTemplate;
            var deletePage = chunk ? AdminPanelPages.DeleteChunk : AdminPanelPages.DeleteTemplate;
            string name = chunk ? "stage4_http_chunk" : "stage4_http_template";
            using var added = await Post(client, add, new()
            {
                ["pageID"] = ((int)addPage).ToString(), ["TemplateModel.Name"] = name, ["TemplateModel.TemplateSource"] = "<b>stage4</b>"
            });
            CheckResponse(added, HttpStatusCode.Created, "создание шаблона или чанка");
            int id = (chunk ? catalog.Current.Chunks : catalog.Current.Templates).Single(row => row.Name == name).Id;
            string editor = await client.GetStringAsync(AdminPath + "?pageID=" + (int)editPage + "&itemID=" + id);
            var form = new Dictionary<string, string>
            {
                ["pageID"] = ((int)editPage).ToString(), ["itemID"] = id.ToString(),
                ["TemplateModel.Name"] = name + "_renamed", ["TemplateModel.TemplateSource"] = "<i>stage4</i>"
            };
            using var renamed = await Post(client, editor, form);
            CheckResponse(renamed, HttpStatusCode.OK, "редактирование и переименование");
            var snapshot = catalog.Current;
            Check((chunk ? snapshot.Chunks : snapshot.Templates).Any(row => row.Id == id && row.Name == name + "_renamed"
                && row.Source == "<i>stage4</i>"), "редактирование опубликовано без перезапуска");
            form["TemplateModel.TemplateSource"] = chunk ? "[#" + name + "_renamed]" : "<image>";
            using var invalid = await Post(client, editor, form);
            CheckResponse(invalid, HttpStatusCode.UnprocessableEntity, "ошибочное редактирование отклонено");
            Check(ReferenceEquals(snapshot, catalog.Current), "после ошибки снимок сохранён");
            using var delete = new HttpRequestMessage(HttpMethod.Delete,
                AdminPath + "?pageID=" + (int)deletePage + "&itemID=" + id);
            delete.Headers.Add("X-CSRF-TOKEN", GetAntiforgery(editor));
            using var deleted = await client.SendAsync(delete);
            CheckResponse(deleted, HttpStatusCode.OK, "удаление шаблона или чанка");
        }
        string settings = await client.GetStringAsync(AdminPath + "?pageID=" + (int)AdminPanelPages.Settings);
        Check(settings.Contains("ProductBlockTemplate", StringComparison.Ordinal), "Razor отдал редактор товарного блока");
        var settingsForm = new Dictionary<string, string>
        {
            ["pageID"] = ((int)AdminPanelPages.EditSettings).ToString(), ["SettingsModel.AccessSettings.MainPage"] = "VeryHigh",
            ["SettingsModel.NumberOfProductsOnPage"] = "2", ["SettingsModel.SearchPageTemplateId"] = "6",
            ["SettingsModel.PageNotFoundTemplateId"] = "4"
        };
        const string marker = "<span data-stage4=\"check\"></span>";
        settingsForm["SettingsModel.ProductBlockTemplate"] = original.ProductBlockSource + marker;
        using var updated = await Post(client, settings, settingsForm);
        CheckResponse(updated, HttpStatusCode.OK, "HTTP-редактирование товарного блока");
        string listing = await ExpectHtml(client, categoryPath, HttpStatusCode.OK, "категория после правки товарного блока");
        Check(listing.Contains(marker, StringComparison.Ordinal), "изменение товарного блока применено на сайте без перезапуска");
        settingsForm["SettingsModel.ProductBlockTemplate"] = original.ProductBlockSource!;
        using var reverted = await Post(client, settings, settingsForm);
        CheckResponse(reverted, HttpStatusCode.OK, "возврат оригинального блока на тестовом сайте");
        Check(original.SameData(catalog.Current), "после проверки редакторов все исходники совпадают с восстановленными");
    }

    internal static async Task<HttpResponseMessage> Post(HttpClient client, string html, Dictionary<string,string> form)
    {
        form["__RequestVerificationToken"] = GetAntiforgery(html);
        return await client.PostAsync(AdminPath, new FormUrlEncodedContent(form));
    }

    private static string GetAntiforgery(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Check(match.Success, "Razor выдал форму с анти-CSRF");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<string> ExpectHtml(HttpClient client, string path, HttpStatusCode status, string label)
    {
        using var response = await client.GetAsync(path);
        CheckResponse(response, status, label);
        string html = await response.Content.ReadAsStringAsync();
        Check(html.Contains('<') && response.Content.Headers.ContentType?.MediaType == "text/html", label);
        return html;
    }

    private static void CheckResponse(HttpResponseMessage response, HttpStatusCode status, string label)
    {
        if (response.StatusCode != status) throw new Stage3Checks.CheckFailed(label + " HTTP " + (int)response.StatusCode);
    }

    internal static CMSDatabase Db(string connection) => new(new DbContextOptionsBuilder<CMSDatabase>().UseNpgsql(connection).Options);

    internal static void Check(bool success, string label)
    {
        if (!success) throw new Stage3Checks.CheckFailed(label);
        Console.WriteLine("PASS " + label);
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => new(canceled: true);
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }
}
