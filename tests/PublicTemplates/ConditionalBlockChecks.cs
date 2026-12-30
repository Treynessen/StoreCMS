using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Backup;
using Treynessen.Functions;

internal static class ConditionalBlockChecks
{
    private const string Password = "OnlySyntheticConditionalFixture!";
    private const string AdminPath = "/stage4-control";
    private const string LegacyTemplate = "[ProductList]\r\n[Product:IfSpecial(<b>[#badge]</b>)]";
    private const string LegacyChunk = "[Product:IfStock(тепло [Product:IfStock([Product:Name])])]";
    private const string LegacyBlock = "<article>[Product:IfSpecial([#badge])]</article>";
    private const string NewTemplate = "[ProductList]\r\n[Product:IfSpecial]<b>[#badge]</b>[/Product:IfSpecial]";
    private const string NewChunk = "[Product:IfStock]тепло [Product:IfStock][Product:Name][/Product:IfStock][/Product:IfStock]";
    private const string NewBlock = "<article>[Product:IfSpecial][#badge][/Product:IfSpecial]</article>";
    private const string Unchanged = "a )] <script>f((1));</script>\n";
    private const string Invalid = "[Product:IfStock(нет закрытия";
    private const string Mistyped = "[Product:IfStock]содержимое [Page:Name][/Product:IfStfock]";
    private const string PublicPath = "/conditions-fixture";

    internal static async Task RunAsync(string clusterPath, string configTemplate)
    {
        string cluster = Path.GetFullPath(clusterPath);
        var pid = File.ReadLines(Path.Combine(cluster, "postmaster.pid")).Take(6).ToArray();
        Check(pid.Length == 6 && Path.GetFullPath(pid[1]) == cluster && pid[3] == "55673" && pid[5] == "127.0.0.1",
            "выделенный локальный кластер для проверки перехода");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 55673, Database = "postgres", Username = "storecms_stage3",
            Pooling = false, Timeout = 5, CommandTimeout = 30, IncludeErrorDetail = false
        };
        Check(Path.GetFullPath((string)(await Sql(settings.ConnectionString, "SHOW data_directory"))!) == cluster,
            "сервер использует выделенный каталог данных");
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string work = Path.Combine(Path.GetDirectoryName(cluster)!, "conditions-" + suffix);
        Directory.CreateDirectory(work);
        settings.Database = "storecms_article_conditions_" + suffix;
        string connection = settings.ConnectionString;
        int admin = await ProductArticleChecks.CreateLegacySchemaAsync(connection, Password, withPublicTemplates: true);
        await Stage3Checks.Install(connection, "InstallationPreserved");
        await Sql(connection, """
            INSERT INTO public."Templates" ("Name","TemplateSource","TemplatePath")
            VALUES ('conditional',@template,'~/Views/Templates/conditional.cshtml'), ('untouched',@unchanged,'~/Views/Templates/untouched.cshtml');
            INSERT INTO public."Chunks" ("Name","TemplateSource","TemplatePath") VALUES ('badge',@chunk,'~/Views/Chunks/badge.cshtml');
            INSERT INTO public."ProductBlock" ("ID","TemplateSource") VALUES (0,@block);
            INSERT INTO public."UsualPages" ("RequestPathHash","Title","PageName","Alias","RequestPath","Published","TemplateId","IsIndex","IsFollow")
            VALUES (@hash,'Проверка','Проверка','conditions-fixture',@path,true,2,true,true);
            """, ("template", LegacyTemplate), ("unchanged", Unchanged), ("chunk", LegacyChunk), ("block", LegacyBlock),
            ("hash", OtherFunctions.GetHashFromString(PublicPath)), ("path", PublicPath));
        byte[] legacyE19 = await Export(connection, work);

        await Sql(connection, """UPDATE public."Chunks" SET "TemplateSource"=@source WHERE "ID"=1""", ("source", Invalid));
        await Sql(connection, """UPDATE public."Templates" SET "TemplateSource"=@source WHERE "ID"=2""", ("source", Mistyped));
        await Start(async (client, _) =>
        {
            Check((await client.GetStringAsync(PublicPath)).Contains(Mistyped, StringComparison.Ordinal),
                "HTTP выводит ошибочный блок целиком, включая неподставленное содержимое");
            Check(Equals(Invalid, await Sql(connection, """SELECT "TemplateSource" FROM public."Chunks" WHERE "ID"=1""")) &&
                Equals(NewTemplate, await Sql(connection, """SELECT "TemplateSource" FROM public."Templates" WHERE "ID"=1""")) &&
                Equals(NewBlock, await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
                "запуск сохраняет некорректное старое условие и преобразует корректные соседние исходники");
        });
        await Sql(connection, """UPDATE public."Chunks" SET "TemplateSource"=@source WHERE "ID"=1""", ("source", LegacyChunk));
        await Sql(connection, """UPDATE public."Templates" SET "TemplateSource"=@source WHERE "ID"=2""", ("source", Unchanged));

        object? untouchedVersion = await Sql(connection, """SELECT xmin::text FROM public."Templates" WHERE "ID"=2""");
        await Start(async (_, _) =>
        {
            await CheckSources(connection);
            Check(Equals(untouchedVersion, await Sql(connection, """SELECT xmin::text FROM public."Templates" WHERE "ID"=2""")),
                "соседний исходник без старых условий не переписан");
        });
        string convertedState = await StoredState(connection);
        await Start(async (_, _) => Check(await StoredState(connection) == convertedState, "повторный запуск сохраняет версии всех строк DSL"));
        Check(await Sql(connection, """SELECT count(*) FROM public."__EFMigrationsHistory" """) is 5L, "профиль E19 и пять миграций сохранены");

        byte[] newE19 = await Export(connection, work);
        using (var validation = await new DatabaseBackupValidator(work).ValidateAsync(new MemoryStream(newE19)))
            Check(validation.Success && validation.FormatVersion == 2 && validation.Profile == "E19", "новый экспорт сохраняет JSON v2/E19");
        string json = Encoding.UTF8.GetString(newE19);
        Check(json.Contains("[/Product:IfStock]", StringComparison.Ordinal) && !json.Contains("[Product:IfStock(", StringComparison.Ordinal),
            "экспорт содержит преобразованный текст");

        byte[] legacyE18 = Stage3Checks.Rewrite(legacyE19, payload =>
        {
            payload["schema"]!["profile"] = "E18";
            payload["schema"]!["migrations"]!.AsArray().RemoveAt(4);
        });
        byte[] legacyE17 = Stage3Checks.Rewrite(legacyE18, payload =>
        {
            payload["formatVersion"] = 1;
            payload["schema"]!["profile"] = "E17";
            payload["schema"]!["migrations"]!.AsArray().RemoveAt(3);
            payload["tables"]!.AsObject().Remove("ProductBlock");
        });
        foreach (var (label, backup, block) in new (string, byte[], string?)[]
        {
            ("v1/E17", legacyE17, LegacyBlock), ("v2/E18", legacyE18, null),
            ("v2/E19 старый синтаксис", legacyE19, null), ("v2/E19 новый синтаксис", newE19, null)
        })
        {
            await Sql(connection, """UPDATE public."Templates" SET "TemplateSource"='до восстановления' WHERE "ID"=1""");
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(backup));
            Check(await Stage3Checks.ExecuteRestore(connection, work, backup, admin, Password, block) == DatabaseRestoreStatus.Restored,
                "восстановление " + label);
            Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(backup)) == hash, "оригинальная копия сохранена " + label);
            await CheckSources(connection);
        }

        Check(await Stage3Checks.ExecuteRestore(connection, work, legacyE17, admin, Password, null) ==
            DatabaseRestoreStatus.ProductBlockRequired, "E17 по-прежнему требует исходник используемого товарного блока");
        byte[] invalidBackup = Stage3Checks.Rewrite(legacyE19, payload =>
        {
            payload["tables"]!["Chunks"]!["rows"]![0]!["TemplateSource"] = Invalid;
            payload["tables"]!["Templates"]!["rows"]![1]!["TemplateSource"] = Mistyped;
            payload["tables"]!["ProductBlock"]!["rows"]![0]!["TemplateSource"] = Mistyped + "[Product:IfSpecial]ok[/Product:IfSpecial]";
        });
        Check(await Stage3Checks.ExecuteRestore(connection, work, invalidBackup, admin, Password, null) ==
            DatabaseRestoreStatus.Restored, "валидный JSON с некорректными условиями восстановлен");
        await Start(async (client, _) =>
        {
            Check((await client.GetStringAsync(PublicPath)).Contains(Mistyped, StringComparison.Ordinal) &&
                Equals(Invalid, await Sql(connection, """SELECT "TemplateSource" FROM public."Chunks" WHERE "ID"=1""")) &&
                Equals(Mistyped + "[Product:IfSpecial]ok[/Product:IfSpecial]",
                    await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
                "после восстановления дефектные исходники сохранены, публичный вывод доступен");
        });
        byte[] corrupted = (byte[])legacyE19.Clone();
        int letter = Encoding.UTF8.GetString(corrupted).IndexOf("conditional", StringComparison.Ordinal);
        Check(letter >= 0, "маркер для проверки контрольной суммы найден");
        int offset = Encoding.UTF8.GetByteCount(Encoding.UTF8.GetString(corrupted).AsSpan(0, letter));
        corrupted[offset] = (byte)'x';
        using (var validation = await new DatabaseBackupValidator(work).ValidateAsync(new MemoryStream(corrupted)))
            Check(!validation.Success && validation.Error.Code == BackupValidationIssue.Integrity, "исходный SHA-256 проверяется до преобразования");

        Check(await Stage3Checks.ExecuteRestore(connection, work, legacyE19, admin, Password, null, async (transaction, token) =>
        {
            await transaction.CommitAsync(token);
            throw new IOException("Синтетическое отсутствие подтверждения COMMIT");
        }) == DatabaseRestoreStatus.Restored, "неподтверждённый COMMIT сверяется по преобразованным данным");
        await CheckSources(connection);
        await Sql(connection, """
            UPDATE public."Templates" SET "TemplateSource"=@source WHERE "ID"=1;
            DELETE FROM public."ProductBlock" WHERE "ID"=0;
            """, ("source", "[Product:IfSpecial]<b>[#badge]</b>[/Product:IfSpecial]"));
        await Start((client, anonymous) => CheckEditors(client, anonymous, connection));

        Task Start(Func<HttpClient, string, Task> check) =>
            Stage4Checks.CheckHttp(connection, Path.Combine(work, "runtime"), configTemplate, null, null, check: check);
    }

    private static async Task CheckSources(string connection)
    {
        Check(Equals(NewTemplate, await Sql(connection, """SELECT "TemplateSource" FROM public."Templates" WHERE "ID"=1""")) &&
            Equals(Unchanged, await Sql(connection, """SELECT "TemplateSource" FROM public."Templates" WHERE "ID"=2""")) &&
            Equals(NewChunk, await Sql(connection, """SELECT "TemplateSource" FROM public."Chunks" WHERE "ID"=1""")) &&
            Equals(NewBlock, await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
            "посимвольная сверка шаблонов, чанка и товарного блока");
    }

    private static async Task CheckEditors(HttpClient client, string anonymous, string connection)
    {
        using var login = await Stage4Checks.Post(client, anonymous,
            new() { ["pageID"] = ((int)AdminPanelPages.LoginForm).ToString(), ["Login"] = "admin", ["Password"] = Password });
        Check(login.StatusCode == HttpStatusCode.OK, "вход администратора по HTTPS");
        foreach (var (addPage, editPage, table) in new[]
        {
            (AdminPanelPages.AddTemplate, AdminPanelPages.EditTemplate, "Templates"),
            (AdminPanelPages.AddChunk, AdminPanelPages.EditChunk, "Chunks")
        })
        {
            const string addSource = "[Product:IfSpecial]\r\n<b>new</b>\r\n[/Product:IfSpecial]";
            const string editSource = "[Product:IfStock][Product:IfStock][Page:Name][/Product:IfStock][/Product:IfStock]";
            string add = await client.GetStringAsync(AdminPath + "?pageID=" + (int)addPage);
            var form = new Dictionary<string, string>
            {
                ["pageID"] = ((int)addPage).ToString(), ["TemplateModel.Name"] = "blocks_test",
                ["TemplateModel.TemplateSource"] = addSource
            };
            using var created = await Stage4Checks.Post(client, add, form);
            Check(created.StatusCode == HttpStatusCode.Created, "создание через редактор " + table);
            string projection = $"""SELECT "TemplateSource" FROM public."{table}" WHERE "Name"='blocks_test'""";
            Check(Equals(addSource, await Sql(connection, projection)), "сохранён многострочный исходник " + table);
            object? id = await Sql(connection, $"""SELECT "ID" FROM public."{table}" WHERE "Name"='blocks_test'""");
            string edit = await client.GetStringAsync(AdminPath + "?pageID=" + (int)editPage + "&itemID=" + id);
            form["pageID"] = ((int)editPage).ToString();
            form["itemID"] = id!.ToString()!;
            form["TemplateModel.TemplateSource"] = editSource;
            using var edited = await Stage4Checks.Post(client, edit, form);
            Check(edited.StatusCode == HttpStatusCode.OK && Equals(editSource, await Sql(connection, projection)),
                "редактирование с вложенными блоками " + table);
            form["TemplateModel.TemplateSource"] = Mistyped;
            using var accepted = await Stage4Checks.Post(client, edit, form);
            Check(accepted.StatusCode == HttpStatusCode.OK && Equals(Mistyped, await Sql(connection, projection)),
                "редактор сохраняет некорректный блок без изменений " + table);
        }

        string settings = await client.GetStringAsync(AdminPath + "?pageID=" + (int)AdminPanelPages.Settings);
        const string editedBlock = "[Product:IfSpecial]\n[Product:IfStock][#badge][/Product:IfStock]\n[/Product:IfSpecial]";
        var settingsForm = new Dictionary<string, string>
        {
            ["pageID"] = ((int)AdminPanelPages.EditSettings).ToString(),
            ["SettingsModel.AccessSettings.MainPage"] = "VeryHigh", ["SettingsModel.NumberOfProductsOnPage"] = "2",
            ["SettingsModel.PageNotFoundTemplateId"] = "4", ["SettingsModel.SearchPageTemplateId"] = "6",
            ["SettingsModel.ProductBlockTemplate"] = editedBlock
        };
        using var updated = await Stage4Checks.Post(client, settings, settingsForm);
        Check(updated.StatusCode == HttpStatusCode.OK &&
            Equals(editedBlock, await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
            "создание товарного блока с вложенными условиями через редактор");
        settingsForm["SettingsModel.ProductBlockTemplate"] = Mistyped;
        using var acceptedBlock = await Stage4Checks.Post(client, settings, settingsForm);
        Check(acceptedBlock.StatusCode == HttpStatusCode.OK &&
            Equals(Mistyped, await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
            "редактор товарного блока сохраняет несовпадающий закрывающий маркер");
        settingsForm["SettingsModel.ProductBlockTemplate"] = NewBlock;
        using var replacedBlock = await Stage4Checks.Post(client, settings, settingsForm);
        Check(replacedBlock.StatusCode == HttpStatusCode.OK &&
            Equals(NewBlock, await Sql(connection, """SELECT "TemplateSource" FROM public."ProductBlock" WHERE "ID"=0""")),
            "редактирование существующего товарного блока");
    }

    private static async Task<byte[]> Export(string connection, string work)
    {
        using var backup = await new DatabaseBackupExporter(connection, work, NullLogger<DatabaseBackupExporter>.Instance).ExportAsync();
        using var bytes = new MemoryStream();
        await backup.Content.CopyToAsync(bytes);
        return bytes.ToArray();
    }

    private static async Task<string> StoredState(string connection) => (string)(await Sql(connection, """
        SELECT jsonb_build_array(
            (SELECT jsonb_agg(jsonb_build_array("ID", "TemplateSource", xmin::text) ORDER BY "ID") FROM public."Templates"),
            (SELECT jsonb_agg(jsonb_build_array("ID", "TemplateSource", xmin::text) ORDER BY "ID") FROM public."Chunks"),
            (SELECT jsonb_agg(jsonb_build_array("ID", "TemplateSource", xmin::text) ORDER BY "ID") FROM public."ProductBlock")
        )::text
        """))!;

    private static async Task<object?> Sql(string connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }

    private static void Check(bool success, string label) => Stage4Checks.Check(success, label);
}
