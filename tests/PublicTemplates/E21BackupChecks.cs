using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Treynessen.Database.Backup;
using Treynessen.Hosting;

internal static class E21BackupChecks
{
    private sealed record Scenario(string Connection, string Root, string Backup, string Password);
    private static int checks;

    internal static async Task RunAsync()
    {
        var fixture = JsonSerializer.Deserialize<Scenario>(await Console.In.ReadToEndAsync())!;
        string scope = Path.Combine(fixture.Root, "restore-faults");
        string feeds = Path.Combine(scope, "feeds");
        Directory.CreateDirectory(feeds);
        string cache = Path.Combine(feeds, $"feed-1-{new string('A', 64)}.cache");
        await File.WriteAllTextAsync(cache, "тестовый прежний кеш");
        await using var connection = new NpgsqlConnection(fixture.Connection);
        await connection.OpenAsync();
        await using (var diverge = new NpgsqlCommand("""UPDATE public."ProductPages" SET "InStock"=false""", connection))
            await diverge.ExecuteNonQueryAsync();
        var before = await FingerprintAsync(connection);

        await using (var input = File.OpenRead(fixture.Backup))
        using (var copy = await new DatabaseBackupValidator(scope).ValidateAsync(input))
        {
            Check(copy.Success && copy.Profile == "E20", "подтверждена историческая копия");
            var (failed, maintenance, stop) = await RunRestore(copy.File, async (transaction, token) =>
            {
                await using var error = new NpgsqlCommand("SELECT 1 / 0", transaction.Connection, transaction);
                await error.ExecuteNonQueryAsync(token);
            });
            Check(failed.Status == DatabaseRestoreStatus.RolledBack && stop == null,
                "ошибка PostgreSQL до COMMIT подтверждена как откат через новое соединение");
            Check(File.Exists(cache) && await FingerprintAsync(connection) == before,
                "при откате кеш, строки и последовательности в точности сохранены");
            using var admission = maintenance.TryEnter();
            Check(admission != null, "после подтверждённого отката запросы снова допущены");
        }

        await using (var input = File.OpenRead(fixture.Backup))
        using (var copy = await new DatabaseBackupValidator(scope).ValidateAsync(input))
        {
            var (restored, maintenance, stop) = await RunRestore(copy.File, async (transaction, token) =>
            {
                await transaction.CommitAsync(token);
                throw new IOException("Тестовая потеря подтверждения COMMIT.");
            });
            Check(restored.Status == DatabaseRestoreStatus.Restored && stop != null,
                "потерянное подтверждение разрешено независимым чтением");
            using var admission = maintenance.TryEnter();
            Check(admission == null && !File.Exists(cache), "старый worker закрыт, кеш удалён до допуска");
            await using var actual = new NpgsqlCommand("""
                SELECT bool_and("InStock") AND
                  (SELECT "TemplateSource" LIKE '%[Product:PricePair-Formatted-Span]%' FROM public."Feeds" WHERE "ID"=1)
                FROM public."ProductPages"
                """, connection);
            Check(await actual.ExecuteScalarAsync() is true, "отпечаток разрешён для преобразованного фида и значений true");
            Check(!File.Exists(Path.Combine(scope, "App_Data", "DatabaseRestore", "pending.json")), "маркер разрешён и снят");
            stop!();
        }
        Console.WriteLine($"PASS E21.3: транзакции ({checks} проверок)");

        async Task<(DatabaseRestoreResult Result, DatabaseMaintenance Maintenance, Action? Stop)> RunRestore(
            ValidatedDatabaseBackup file, Func<NpgsqlTransaction, CancellationToken, Task> commit)
        {
            var lifetime = new TestLifetime();
            var maintenance = new DatabaseMaintenance();
            var service = new DatabaseRestoreService(maintenance, new EngineRestart(true, lifetime), scope,
                () => fixture.Connection, lifetime, commit);
            Action? stop = null;
            var result = await service.RestoreAsync(file, 1, fixture.Password, callback => stop = callback);
            return (result, maintenance, stop);
        }
    }

    private static async Task<string> FingerprintAsync(NpgsqlConnection connection)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        var database = new RestoreDatabase(connection, transaction);
        await database.LockAsync(default);
        return await database.FingerprintAsync(default);
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException(label);
        checks++;
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => new(true);
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }
}
