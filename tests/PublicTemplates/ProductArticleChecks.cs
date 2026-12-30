using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Backup;
using Treynessen.Functions;
using Treynessen.Security;

internal static class ProductArticleChecks
{
    private const string Password = "OnlySyntheticArticleFixture!";
    private const string Article = """  0007_АБ/漢字. "Mix" 'x' & <mark> 😀  """;
    private const string UpdatedArticle = """  0009-Ж_é / \ "' & <b>  """;
    private const string ProductContent = "<strong>Content new &amp; HTML</strong>";
    private const string TemplateSource = """
        <p id="output" title="[Product:Article]">[Product:Article]|[Product:Description]|[Page:Description]|[Product:ShortDescription]|[Page:Content]</p>
        """;
    private const string AdminPath = "/stage4-control";
    private const string CatalogPath = "/fixture-catalog";
    private const string ExistingPath = CatalogPath + "/original";
    private const string NewPath = CatalogPath + "/new-product";

    internal static async Task RunAsync(string clusterPath, string configTemplate)
    {
        string cluster = Path.GetFullPath(clusterPath);
        var pid = File.ReadLines(Path.Combine(cluster, "postmaster.pid")).Take(6).ToArray();
        Check(pid.Length == 6 && Path.GetFullPath(pid[1]) == cluster && pid[5] == "127.0.0.1" &&
            pid[3] == "55673", "выделенный локальный кластер");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(pid[3]), Database = "postgres", Username = "storecms_stage3",
            Pooling = false, Timeout = 5, CommandTimeout = 30, IncludeErrorDetail = false
        };
        Check(Path.GetFullPath((string)(await Sql(settings.ConnectionString, "SHOW data_directory"))!) == cluster,
            "PostgreSQL использует только выделенный тестовый каталог");
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string work = Path.Combine(Path.GetDirectoryName(cluster)!, "article-test-" + suffix);
        Directory.CreateDirectory(work);
        settings.Database = "storecms_article_" + suffix;
        var connection = settings.ConnectionString;
        int admin = await CreateLegacySchemaAsync(connection, Password, withPublicTemplates: true);

        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var populate = new NpgsqlCommand("""
                INSERT INTO public."Templates" ("Name","TemplateSource","TemplatePath")
                VALUES ('fixture',@source,'~/Views/Templates/fixture.cshtml'), ('second','Second','~/Views/Templates/second.cshtml');
                INSERT INTO public."Chunks" ("ID","Name","TemplateSource","TemplatePath")
                VALUES (2,'second','Second','~/Views/Chunks/second.cshtml'), (1,'first','First','~/Views/Chunks/first.cshtml');
                INSERT INTO public."Redirections" ("ID","RequestPathHash","RequestPath","RedirectionPath")
                VALUES (2,@secondHash,'/second-redirect','/target-two'), (1,@firstHash,'/first-redirect','/target-one');
                INSERT INTO public."SynonymsForStrings" ("ID","String","Synonym")
                VALUES (2,'second','synonym two'), (1,'first','synonym one');
                INSERT INTO public."CategoryPages" ("ProductsCount","RequestPathHash","Title","PageName","Alias","RequestPath",
                     "Published","IsIndex","IsFollow","TemplateId","Content")
                VALUES (1,@categoryHash,'Каталог','Каталог','fixture-catalog',@categoryPath,true,true,true,1,'Category content');
                INSERT INTO public."ProductPages" ("Price","OldPrice","Barcode","ShortDescription","SpecialProduct","LastUpdate",
                    "PreviousPageID","RequestPathHash","Title","PageName","Alias","RequestPath","TemplateId","Content","Published",
                    "PageDescription","IsIndex","IsFollow")
                VALUES (13,0,'000001','Short',false,TIMESTAMP '2026-01-02 03:04:05',1,@productHash,'Товар','Товар','original',@productPath,1,
                    'Content',true,'Meta description',true,true);
                """, db);
            populate.Parameters.AddWithValue("source", TemplateSource);
            populate.Parameters.AddWithValue("firstHash", OtherFunctions.GetHashFromString("/first-redirect"));
            populate.Parameters.AddWithValue("secondHash", OtherFunctions.GetHashFromString("/second-redirect"));
            populate.Parameters.AddWithValue("categoryHash", OtherFunctions.GetHashFromString(CatalogPath));
            populate.Parameters.AddWithValue("categoryPath", CatalogPath);
            populate.Parameters.AddWithValue("productHash", OtherFunctions.GetHashFromString(ExistingPath));
            populate.Parameters.AddWithValue("productPath", ExistingPath);
            await populate.ExecuteNonQueryAsync();
        }

        await Stage3Checks.Install(connection, "InstallationPreserved", () => throw new Stage3Checks.CheckFailed("E18 запросил файл"));
        using (var db = Stage4Checks.Db(connection))
        {
            var existing = await db.ProductPages.SingleAsync();
            Check(existing.Article == null && existing.Barcode == "000001" && existing.Price == 13 && existing.ID == 1
                && existing.PreviousPageID == 1 && existing.TemplateId == 1 && existing.PageDescription == "Meta description",
                "миграция E18: пустой артикул и сохранённые данные, идентификаторы и связи");
        }
        Check(await Sql(connection, """SELECT count(*) FROM public."__EFMigrationsHistory" """) is 5L, "записана пятая миграция");

        string runtime = Path.Combine(work, "runtime");
        await WithHttp(async (client, anonymous) =>
        {
            string existing = await client.GetStringAsync(ExistingPath);
            Check(existing.Contains(">|Content|Meta description|Short|Content</p>", StringComparison.Ordinal),
                "публичный HTML без артикула, содержимое и оба прежних описания");
            string category = await client.GetStringAsync(CatalogPath);
            Check(category.Contains("||||Category content</p>", StringComparison.Ordinal),
                "вне модели товара описание пусто, содержимое категории сохранено");
            using var login = await Stage4Checks.Post(client, anonymous,
                new() { ["pageID"] = ((int)AdminPanelPages.LoginForm).ToString(), ["Login"] = "admin", ["Password"] = Password });
            Check(login.StatusCode == HttpStatusCode.OK, "вход администратора по HTTPS");
            string create = await client.GetStringAsync(AdminPath + "?pageID=" + (int)AdminPanelPages.AddProduct + "&itemID=1");
            Check(FieldsShareRow(create) && HasUnrestrictedArticleInput(create), "форма создания: штрих-код и артикул расположены как цены");
            var form = Form(Article);
            using var added = await Stage4Checks.Post(client, create, form);
            Check(added.StatusCode == HttpStatusCode.Created, "создание товара с артикулом через HTTP");
            string output = await client.GetStringAsync(NewPath);
            CheckRendered(output, Article, "создание: исходный артикул, безопасный HTML и совпадение обеих подстановок содержимого");

            int id;
            using (var db = Stage4Checks.Db(connection))
            {
                var product = await db.ProductPages.SingleAsync(p => p.RequestPath == NewPath);
                id = product.ID;
                Check(product.Article == Article && product.Barcode == "000002", "запись артикула и штрих-кода независима");
            }
            string editor = await client.GetStringAsync(AdminPath + "?pageID=" + (int)AdminPanelPages.EditProduct + "&itemID=" + id);
            Check(FieldsShareRow(editor) && HasUnrestrictedArticleInput(editor) &&
                ReadAttribute(editor, """id="Article"[^>]*\bvalue="([^"]*)""") == Article,
                "форма редактирования показывает исходный артикул");
            form["pageID"] = ((int)AdminPanelPages.EditProduct).ToString();
            form["itemID"] = id.ToString();
            form["PageModel.Article"] = UpdatedArticle;
            using var edited = await Stage4Checks.Post(client, editor, form);
            Check(edited.StatusCode == HttpStatusCode.OK, "редактирование артикула со специальными символами");
            CheckRendered(await client.GetStringAsync(NewPath), UpdatedArticle, "редактирование: исходный артикул и безопасный HTML");
            using (var db = Stage4Checks.Db(connection))
                Check((await db.ProductPages.SingleAsync(p => p.ID == id)).Article == UpdatedArticle,
                    "PostgreSQL сохраняет новое значение без изменений");
            form.Remove("PageModel.Article");
            using var oldForm = await Stage4Checks.Post(client, editor, form);
            Check(oldForm.StatusCode == HttpStatusCode.OK, "сохранение прежней формой без поля");
            CheckRendered(await client.GetStringAsync(NewPath), UpdatedArticle, "отсутствие поля в POST сохраняет артикул");
            form["PageModel.Article"] = "";
            using var cleared = await Stage4Checks.Post(client, editor, form);
            Check(cleared.StatusCode == HttpStatusCode.OK, "сохранение пустого артикула");
            CheckRendered(await client.GetStringAsync(NewPath), "", "пустое поле очищает артикул");
            form["PageModel.Article"] = UpdatedArticle;
            using var reset = await Stage4Checks.Post(client, editor, form);
            Check(reset.StatusCode == HttpStatusCode.OK, "товар снова сохранён с артикулом для резервной копии");

            var duplicate = Form(UpdatedArticle);
            duplicate["PageModel.Alias"] = "duplicate-article";
            using var second = await Stage4Checks.Post(client, create, duplicate);
            Check(second.StatusCode == HttpStatusCode.Created, "повторяющийся артикул разрешён");
            await CheckAdminOrder(client, edit: true);
            using (var db = Stage4Checks.Db(connection))
                Check((await db.Templates.SingleAsync(t => t.ID == 1)).TemplateSource == TemplateSource + "\n" &&
                    (await db.Chunks.SingleAsync(c => c.ID == 1)).TemplateSource == "Updated chunk" &&
                    (await db.Redirections.SingleAsync(r => r.ID == 1)).RedirectionPath == "/new-target" &&
                    (await db.SynonymsForStrings.SingleAsync(s => s.ID == 1)).Synonym == "changed synonym",
                    "изменения всех четырёх записей подтверждены чтением PostgreSQL");
        });

        await WithHttp(async (client, anonymous) =>
        {
            CheckRendered(await client.GetStringAsync(NewPath), UpdatedArticle, "повторный запуск сохраняет артикул и вывод");
            using var login = await Stage4Checks.Post(client, anonymous,
                new() { ["pageID"] = ((int)AdminPanelPages.LoginForm).ToString(), ["Login"] = "admin", ["Password"] = Password });
            Check(login.StatusCode == HttpStatusCode.OK, "вход после повторного запуска");
            await CheckAdminOrder(client, edit: false);
        });

        byte[] exportBytes;
        using (var backup = await new DatabaseBackupExporter(connection, work, NullLogger<DatabaseBackupExporter>.Instance).ExportAsync())
        using (var buffer = new MemoryStream())
        {
            await backup.Content.CopyToAsync(buffer);
            exportBytes = buffer.ToArray();
        }
        using (var verified = await new DatabaseBackupValidator(work).ValidateAsync(new MemoryStream(exportBytes)))
            Check(verified.Success && verified.FormatVersion == 2 && verified.Profile == "E19", "экспорт JSON v2 профиля E19");
        await Sql(connection, """UPDATE public."ProductPages" SET "Article"=NULL""");
        Check(await Stage3Checks.ExecuteRestore(connection, work, exportBytes, admin, Password, null) ==
            DatabaseRestoreStatus.Restored, "штатное восстановление JSON v2 с артикулом");
        using (var db = Stage4Checks.Db(connection))
            Check(await db.ProductPages.CountAsync(p => p.Article == UpdatedArticle) == 2, "артикулы восстановлены точно");

        var oldBytes = Stage3Checks.Rewrite(exportBytes, payload =>
        {
            var schema = payload["schema"]!.AsObject();
            schema["profile"] = "E18";
            schema["migrations"]!.AsArray().RemoveAt(4);
            foreach (var row in payload["tables"]!["ProductPages"]!["rows"]!.AsArray()) row!.AsObject().Remove("Article");
        });
        Check(await Stage3Checks.ExecuteRestore(connection, work, oldBytes, admin, Password, null) ==
            DatabaseRestoreStatus.Restored, "штатное восстановление прежнего JSON v2 профиля E18");
        using (var db = Stage4Checks.Db(connection))
            Check(await db.ProductPages.CountAsync() == 3 && !await db.ProductPages.AnyAsync(p => p.Article != null)
                && await db.ProductPages.AnyAsync(p => p.ID == 1 && p.TemplateId == 1 && p.PreviousPageID == 1 && p.Barcode == "000001"),
                "старый JSON: артикулы пусты, товары, связи и штрих-код сохранены");

        byte[] missing = Stage3Checks.Rewrite(exportBytes, payload =>
            payload["tables"]!["ProductPages"]!["rows"]![0]!.AsObject().Remove("Article"));
        using (var rejected = await new DatabaseBackupValidator(work).ValidateAsync(new MemoryStream(missing)))
            Check(!rejected.Success && rejected.Error.Code == BackupValidationIssue.Structure, "профиль E19 отклоняет неполную строку товара");

        byte[] v1 = Stage3Checks.Rewrite(oldBytes, payload =>
        {
            payload["formatVersion"] = 1;
            var schema = payload["schema"]!.AsObject();
            schema["profile"] = "E17";
            schema["migrations"]!.AsArray().RemoveAt(3);
            payload["tables"]!.AsObject().Remove("ProductBlock");
        });
        Check(await Stage3Checks.ExecuteRestore(connection, work, v1, admin, Password, null) ==
            DatabaseRestoreStatus.Restored, "совместимость JSON v1 сохраняется");

        settings.Database = "storecms_article_fresh_" + suffix;
        await Stage3Checks.Install(settings.ConnectionString, "InstallationCompleted");
        using (var db = Stage4Checks.Db(settings.ConnectionString))
        {
            var owner = await db.Users.SingleAsync();
            Check(owner.Login == "admin" && owner.RequirePasswordChange && SecurityFunctions.VerifyPassword(owner, "admin")
                && !await db.ProductPages.AnyAsync(), "чистая установка E19 сохраняет контракт admin/admin");
        }

        Task WithHttp(Func<HttpClient, string, Task> check) =>
            Stage4Checks.CheckHttp(connection, runtime, configTemplate, null, null, check: check);
    }

    private static Dictionary<string, string> Form(string article) => new()
    {
        ["pageID"] = ((int)AdminPanelPages.AddProduct).ToString(), ["itemID"] = "1",
        ["PageModel.Title"] = "Product new", ["PageModel.PageName"] = "Product new", ["PageModel.Alias"] = "new-product",
        ["PageModel.Price"] = "18", ["PageModel.OldPrice"] = "20", ["PageModel.TemplateId"] = "1",
        ["PageModel.Barcode"] = "000002", ["PageModel.Article"] = article, ["PageModel.Published"] = "true",
        ["PageModel.PageDescription"] = "Meta new", ["PageModel.ShortDescription"] = "Short new",
        ["PageModel.Content"] = ProductContent
    };

    private static void CheckRendered(string html, string article, string label)
    {
        string title = ReadAttribute(html, """id="output"\s+title="([^"]*)""");
        var output = Regex.Match(html, """<p id="output" title="[^"]*">([^<]*)\|([^|]*)\|Meta new\|Short new\|([^|]*)</p>""");
        Check(title == article && output.Success && WebUtility.HtmlDecode(output.Groups[1].Value) == article &&
            output.Groups[2].Value == ProductContent && output.Groups[3].Value == ProductContent, label);
    }

    private static string ReadAttribute(string html, string pattern)
    {
        var match = Regex.Match(html, pattern);
        Check(match.Success, "атрибут присутствует в HTML");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static bool HasUnrestrictedArticleInput(string html)
    {
        var input = Regex.Match(html, """<input[^>]*\bid="Article"[^>]*>""");
        return input.Success && !Regex.IsMatch(input.Value, @"\s(?:pattern|maxlength|required)\b");
    }

    private static async Task CheckAdminOrder(HttpClient client, bool edit)
    {
        await CheckList(AdminPanelPages.Templates, AdminPanelPages.EditTemplate, "template",
            new() { ["TemplateModel.Name"] = "fixture", ["TemplateModel.TemplateSource"] = TemplateSource + "\n" });
        await CheckList(AdminPanelPages.Chunks, AdminPanelPages.EditChunk, "chunk",
            new() { ["TemplateModel.Name"] = "first", ["TemplateModel.TemplateSource"] = "Updated chunk" });
        await CheckList(AdminPanelPages.Redirections, AdminPanelPages.EditRedirection, "redirection",
            new() { ["RedirectionModel.RequestPath"] = "/first-redirect", ["RedirectionModel.RedirectionPath"] = "/new-target" });
        await CheckList(AdminPanelPages.SynonymsForStrings, AdminPanelPages.EditSynonymForString, "synonym",
            new() { ["SynonymForStringModel.String"] = "first", ["SynonymForStringModel.Synonym"] = "changed synonym" });

        async Task CheckList(AdminPanelPages list, AdminPanelPages editPage, string kind, Dictionary<string, string> form)
        {
            string listUrl = AdminPath + "?pageID=" + (int)list;
            string html = await client.GetStringAsync(listUrl);
            VerifyOrder(html);
            if (!edit)
                return;
            if (list is AdminPanelPages.Templates or AdminPanelPages.Chunks)
                html = await client.GetStringAsync(AdminPath + "?pageID=" + (int)editPage + "&itemID=1");
            form["pageID"] = ((int)editPage).ToString();
            form["itemID"] = "1";
            using var updated = await Stage4Checks.Post(client, html, form);
            Check(updated.StatusCode == HttpStatusCode.OK, $"запись ID 1 изменена через форму: {list}");
            VerifyOrder(await client.GetStringAsync(listUrl));

            void VerifyOrder(string page)
            {
                string[] ids = Regex.Matches(page, $"""id="delete-button-(\d+)"\s+data-delete-kind="{kind}"[ >]""")
                    .Select(match => match.Groups[1].Value).ToArray();
                Check(ids.SequenceEqual(["1", "2"]), $"порядок ID 1, 2: {list}");
            }
        }
    }

    private static bool FieldsShareRow(string html) => System.Text.RegularExpressions.Regex.IsMatch(html,
        """<div class="price-block">\s*<div>\s*<label for="Barcode"[^>]*>[^<]+</label>\s*<input[^>]*>\s*</div>\s*<div>\s*<label for="Article""");

    internal static async Task<int> CreateLegacySchemaAsync(string connection, string password, bool withPublicTemplates)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        string dbName = settings.Database!;
        Check(dbName.StartsWith("storecms_article_", StringComparison.Ordinal) ||
            dbName.StartsWith("storecms_stage3_upgrade_", StringComparison.Ordinal), "имя синтетической тестовой базы");
        using var quote = new NpgsqlCommandBuilder();
        string database = quote.QuoteIdentifier(dbName);
        settings.Database = "postgres";
        await Sql(settings.ConnectionString, $"CREATE DATABASE {database} TEMPLATE template0 ENCODING 'UTF8'");
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var assembly = typeof(Treynessen.Hosting.CmsStartup).Assembly;
        foreach (string resource in withPublicTemplates ? new[] { "E17Schema", "PublicTemplates" } : ["E17Schema"])
        {
            using var stream = assembly.GetManifestResourceStream("StoreCMS.Installation." + resource + ".sql")!;
            using var reader = new StreamReader(stream);
            await using var ddl = new NpgsqlCommand(await reader.ReadToEndAsync(), db, tx);
            await ddl.ExecuteNonQueryAsync();
        }
        await using var seed = new NpgsqlCommand("""
            INSERT INTO public."UserTypes" ("Name","AccessLevel") VALUES ('Admin',5);
            INSERT INTO public."Users" ("Login","Password","RequirePasswordChange","IdleTime","UserTypeID") VALUES ('admin',@hash,false,10,1);
            INSERT INTO public."SecurityInstallation" ("ID","SchemaVersion","InitializedUtc","LegacyPasswordResetCompleted",
                "SystemUserId","SystemUserTypeId") VALUES (0,3,clock_timestamp(),true,1,1);
            """ + $" COMMENT ON DATABASE {database} IS 'StoreCMS:E17a:completed:v1';", db, tx);
        seed.Parameters.AddWithValue("hash", SecurityFunctions.GetPasswordHash(password));
        await seed.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return 1;
    }

    private static async Task<object?> Sql(string connection, string sql)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }

    private static void Check(bool success, string label) => Stage4Checks.Check(success, label);
}
