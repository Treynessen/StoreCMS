using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Treynessen.LogManagement;
using Treynessen.Security.Installation;
using Treynessen.Security.Installation.Automatic;

namespace Treynessen.Database.Backup;

internal enum BackupFailure { Busy, Profile, SizeLimit, UnsupportedData, Database, Files, Deadline, Forbidden }

internal sealed class DatabaseBackupException(BackupFailure reason) : Exception($"Экспорт БД не завершён ({reason}).")
{
    internal BackupFailure Reason { get; } = reason;
}

internal sealed class DatabaseBackupFile(FileStream content, DateTime createdUtc, Action release) : IDisposable
{
    private Action releaseFile = release;
    internal Stream Content => content;
    internal DateTime CreatedUtc { get; } = createdUtc;

    public void Dispose()
    {
        var cleanup = Interlocked.Exchange(ref releaseFile, null);
        if (cleanup == null) return;
        try { content.Dispose(); }
        finally { cleanup(); }
    }
}

internal sealed class DatabaseBackupExporter(string connectionString, string contentRoot, ILogger<DatabaseBackupExporter> logger)
{
    internal const long MaxFileBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim ExportGate = new(1, 1);
    private static readonly string EngineVersion = typeof(DatabaseBackupExporter).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(DatabaseBackupExporter).Assembly.GetName().Version!.ToString();

    internal async Task<DatabaseBackupFile> ExportAsync(CancellationToken cancellationToken = default, int? requiredSystemUserId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ExportGate.Wait(0)) throw new DatabaseBackupException(BackupFailure.Busy);

        string partial = null;
        string completed = null;
        bool handedOff = false;
        long started = Stopwatch.GetTimestamp();
        FailureStage stage = FailureStage.StageFiles;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ExportTimeout);
        var token = deadline.Token;
        try
        {
            string pending = BackupFiles.NewPartialPath(BackupFiles.Prepare(contentRoot));
            long bytes;
            DateTime createdUtc;
            await using (var file = BackupFiles.OpenWrite(pending))
            {
                partial = pending;
                stage = FailureStage.Read;
                using var output = new BackupJsonWriter(file, MaxFileBytes);
                createdUtc = await WriteSnapshotAsync(output, requiredSystemUserId, token);
                stage = FailureStage.Publish;
                await file.FlushAsync(token);
                bytes = output.BytesWritten;
            }
            token.ThrowIfCancellationRequested();
            string target = Path.ChangeExtension(partial, ".json");
            File.Move(partial, target);
            completed = target;
            var content = new FileStream(completed, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var result = new DatabaseBackupFile(content, createdUtc, () =>
            {
                try { DeleteTemporary(target); }
                finally { ExportGate.Release(); }
            });
            try
            {
                Record(TechnicalCode.DatabaseBackupCompleted, LogLevel.Information, stage, started, count: bytes);
            }
            catch
            {
                content.Dispose();
                throw;
            }
            handedOff = true;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Record(TechnicalCode.DatabaseBackupCancelled, LogLevel.Information, stage, started);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            RecordFailure(FailureStage.Deadline, started);
            throw new DatabaseBackupException(BackupFailure.Deadline);
        }
        catch (DatabaseBackupException)
        {
            RecordFailure(stage, started);
            throw;
        }
        catch (NpgsqlException error) when (error.InnerException is TimeoutException ||
                                           error is PostgresException { SqlState: "55P03" })
        {
            RecordFailure(FailureStage.Deadline, started);
            throw new DatabaseBackupException(BackupFailure.Deadline);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RecordFailure(stage, started);
            throw new DatabaseBackupException(BackupFailure.Files);
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or ArgumentException or
                                      InvalidCastException or OverflowException or TimeoutException)
        {
            RecordFailure(stage, started);
            throw new DatabaseBackupException(error is InvalidCastException or OverflowException
                ? BackupFailure.UnsupportedData : BackupFailure.Database);
        }
        finally
        {
            if (!handedOff)
            {
                try
                {
                    DeleteTemporary(partial);
                    DeleteTemporary(completed);
                }
                finally { ExportGate.Release(); }
            }
        }
    }

    private async Task<DateTime> WriteSnapshotAsync(BackupJsonWriter output, int? requiredSystemUserId, CancellationToken token)
    {
        var settings = PostgreSqlInstallationValidator.CreateReadOnlySettings(connectionString);
        settings.ApplicationName = "StoreCMS.DatabaseBackup";
        settings.CommandTimeout = 30;
        settings.Enlist = false;
        settings.Options = "-c default_transaction_read_only=on -c statement_timeout=30000 -c lock_timeout=5000 " +
            "-c idle_in_transaction_session_timeout=30000";
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            await readOnly.ExecuteNonQueryAsync(token);

        var target = new InstallationTarget(settings.Database, settings.Username, "public");
        DateTime snapshotUtc = DateTime.UtcNow;
        var identity = await PostgreSqlInstallationValidator.ReadIdentityAsync(connection, transaction, target.Schema, token);
        if (InstallationEvaluator.CheckIdentity(identity, target) != null)
            throw new DatabaseBackupException(BackupFailure.Profile);
        var catalog = await PostgreSqlInstallationValidator.ReadCatalogAsync(connection, transaction, target.Schema, token, automatic: true);
        if (InstallationEvaluator.CheckCatalog(catalog, automatic: true, publicTemplates: true, feeds: true, stock: true) != null)
            throw new DatabaseBackupException(BackupFailure.Profile);
        var data = await PostgreSqlInstallationValidator.ReadDataAsync(connection, transaction, token, automatic: true);
        var installation = PostgreSqlInstallationValidator.EvaluateData(data, automatic: true);
        if (!installation.IsInstalled)
            throw new DatabaseBackupException(BackupFailure.Profile);
        await NpgsqlAutomaticInstallationBackend.VerifyReceiptAsync(connection, transaction, installation, token);

        if (requiredSystemUserId.HasValue && data.Markers[0].SystemUserId != requiredSystemUserId)
            throw new DatabaseBackupException(BackupFailure.Forbidden);

        await WriteSnapshotAsync(output, connection, transaction, snapshotUtc, data.Markers[0].Version,
            catalog.Facts["migrationHistory"]!, token);
        await transaction.RollbackAsync(token);
        return snapshotUtc;
    }

    internal static async Task WriteSnapshotAsync(BackupJsonWriter output, NpgsqlConnection connection,
        NpgsqlTransaction transaction, DateTime snapshotUtc, int markerVersion,
        System.Text.Json.Nodes.JsonNode migrationHistory, CancellationToken token)
    {
        await output.StartAsync(token);
        using var json = output.CreatePayloadWriter();
        json.WriteStartObject();
        json.WriteString("format", "storecms-db-backup");
        json.WriteNumber("formatVersion", BackupSchema.CurrentVersion);
        json.WriteString("engineVersion", EngineVersion);
        json.WriteStartObject("schema");
        json.WriteString("profile", BackupSchema.CurrentProfile);
        json.WriteNumber("markerVersion", markerVersion);
        json.WritePropertyName("migrations");
        migrationHistory.WriteTo(json);
        json.WriteEndObject();
        json.WriteString("createdUtc", BackupJsonWriter.FormatTime(snapshotUtc, utc: true));
        json.WriteStartObject("tables");
        var sequences = new List<(string Table, long Next)>();
        foreach (var table in BackupSchema.Tables)
        {
            long maxId = await WriteTableAsync(output, json, table, connection, transaction, token);
            if (table.HasSequence)
                sequences.Add((table.Name, await ReadSequenceAsync(table, maxId, connection, transaction, token)));
        }
        json.WriteEndObject();
        json.WriteStartObject("sequences");
        foreach (var (table, next) in sequences) json.WriteNumber(table, next);
        json.WriteEndObject();
        json.WriteEndObject();

        await output.FinishAsync(json, token);
    }

    private static async Task<long> WriteTableAsync(BackupJsonWriter output, Utf8JsonWriter json, BackupSchema.Table table,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        long count = 0;
        long maxId = 0;
        json.WriteStartObject(table.Name);
        json.WriteStartArray("rows");
        await using var command = new NpgsqlCommand(table.SelectRows, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        while (await reader.ReadAsync(token))
        {
            int id = await reader.GetFieldValueAsync<int>(0, token);
            maxId = Math.Max(maxId, id);
            json.WriteStartObject();
            json.WriteNumber("ID", id);
            for (int ordinal = 1; ordinal < table.Columns.Length; ordinal++)
                await output.WriteColumnAsync(json, table.Columns[ordinal], reader, ordinal, token);
            json.WriteEndObject();
            await output.FlushPayloadAsync(json, token);
            count++;
        }
        json.WriteEndArray();
        json.WriteNumber("count", count);
        json.WriteEndObject();
        return maxId;
    }

    private static async Task<long> ReadSequenceAsync(BackupSchema.Table table, long maxId, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(table.SelectSequence, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new DatabaseBackupException(BackupFailure.Profile);
        long observed = reader.GetInt64(0) + (reader.GetBoolean(1) ? 1 : 0);
        // [Комментарий ИИ-агента]: Последовательность видна вне MVCC-снимка строк, поэтому учитываем обе границы.
        long next = Math.Max(observed, maxId + 1);
        if (next is < 1 or > int.MaxValue) throw new DatabaseBackupException(BackupFailure.UnsupportedData);
        return next;
    }

    private void DeleteTemporary(string path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Record(TechnicalCode.DatabaseBackupFailed, LogLevel.Warning, FailureStage.Cleanup, Stopwatch.GetTimestamp());
        }
    }

    private void RecordFailure(FailureStage stage, long started) =>
        Record(TechnicalCode.DatabaseBackupFailed, LogLevel.Warning, stage, started);

    private void Record(TechnicalCode code, LogLevel level, FailureStage stage, long started, long? count = null) =>
        logger.Record(level, new TechnicalEvent(code, Operation.DatabaseBackup, stage,
            DurationMs: TechnicalLog.Elapsed(started), Count: count));
}
