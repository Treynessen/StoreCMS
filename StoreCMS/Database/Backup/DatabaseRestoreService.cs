using System;
using System.Data;
using System.IO;
using System.Text;
using System.Text.Json;
using Treynessen.TemplatesManagement.PublicTemplates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Treynessen.Hosting;
using Treynessen.Feeds;

namespace Treynessen.Database.Backup;

internal enum DatabaseRestoreStatus
{
    Restored, Busy, RestartUnavailable, Forbidden, Incompatible, LockConflict, SafetyUnavailable,
    VerificationFailed, DatabaseFailed, Cancelled, RolledBack, Indeterminate, ConfirmationRequired, ProductBlockRequired, InvalidPublicTemplates
}

internal enum DatabaseRestoreStage { Deleted, UsersInserted, SequencesRestarted, BeforeCommit }
internal sealed record DatabaseRestoreResult(DatabaseRestoreStatus Status, Guid? SafetyId = null, string SqlState = null);
internal sealed class RestoreRejected(DatabaseRestoreStatus status) : Exception
{
    internal DatabaseRestoreStatus Status { get; } = status;
}

internal sealed class DatabaseRestoreService(DatabaseMaintenance maintenance, EngineRestart restart, string contentRoot,
    Func<string> getConnectionString, IHostApplicationLifetime lifetime,
    Func<NpgsqlTransaction, CancellationToken, Task> commit = null, Action<DatabaseRestoreStage> observe = null)
{
    internal const int LegacyProductBlockLimit = 4 * 1024 * 1024;
    private readonly RestoreFiles files = new(contentRoot);
    private readonly object safetyAccess = new();
    private Guid? activeSafety;

    internal Stream OpenSafety(Guid id) => files.OpenSafety(id);

    internal object ListSafety()
    {
        lock (safetyAccess) return new { limit = RestoreFiles.SafetyLimit, files = files.ListSafety(activeSafety) };
    }

    internal SafetyDeletion DeleteSafety(Guid id)
    {
        lock (safetyAccess) return files.DeleteSafety(id, activeSafety);
    }

    internal async Task<DatabaseRestoreResult> RestoreAsync(ValidatedDatabaseBackup backup, int authenticatedUserId,
        string backupOwnerPassword, Action<Action> requestRestart, DatabaseMaintenance.WorkLease initiator = null,
        CancellationToken cancellationToken = default, string sessionHash = null, bool crossInstallationConfirmed = false,
        string legacyProductBlock = null)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(requestRestart);
        if (!restart.CanRequest) return new(DatabaseRestoreStatus.RestartUnavailable);
        var drain = maintenance.TryClose(initiator);
        if (drain == null) return new(DatabaseRestoreStatus.Busy);
        Guid? safety = null;
        RestorePending pending = null;
        bool keepClosed = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var token = budget.Token;
        try
        {
            await drain.WaitAsync(token);
            if (!restart.CanRequest) return new(DatabaseRestoreStatus.RestartUnavailable);
            keepClosed = true;
            var existing = files.ReadPending();
            if (existing != null)
            {
                maintenance.MarkUnresolved();
                return new(DatabaseRestoreStatus.Indeterminate, existing.SafetyId);
            }
            keepClosed = false;

            var settings = Settings();
            try
            {
                await using var connection = new NpgsqlConnection(settings.ConnectionString);
                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                var database = new RestoreDatabase(connection, transaction);
                var target = await database.LockAsync(token);
                keepClosed = true;
                existing = files.ReadPending();
                if (existing != null)
                {
                    maintenance.MarkUnresolved();
                    return new(DatabaseRestoreStatus.Indeterminate, existing.SafetyId);
                }
                keepClosed = false;
                var (catalog, data) = await database.CheckProfileAsync(token);
                if (sessionHash != null) await database.ConfirmSessionAsync(data, authenticatedUserId, sessionHash, token);
                using var rows = new BackupRestoreRows(backup, legacyProductBlock);
                RestoreDatabase.Authorize(data, backup.Layout.Installation, rows, authenticatedUserId,
                    backupOwnerPassword, crossInstallationConfirmed, token);
                if (backup.Layout.FormatVersion == 1 && legacyProductBlock != null && (string.IsNullOrWhiteSpace(legacyProductBlock) ||
                    legacyProductBlock.Contains('\0') || Encoding.UTF8.GetByteCount(legacyProductBlock) > LegacyProductBlockLimit))
                    throw new RestoreRejected(DatabaseRestoreStatus.ProductBlockRequired);
                await database.LockSequencesAsync(token);
                var plan = await database.PlanSequencesAsync(backup.Layout, token);
                Guid id = Guid.NewGuid();
                lock (safetyAccess) activeSafety = id;
                try { await files.CreateSafetyAsync(id, connection, transaction, catalog, data, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or DatabaseBackupException
                                              or BackupValidationException or JsonException)
                {
                    throw new RestoreRejected(DatabaseRestoreStatus.SafetyUnavailable);
                }
                safety = id;
                string before = await database.FingerprintAsync(token);

                await database.ReplaceAsync(rows, plan, observe, token);
                await database.VerifyValuesAsync(rows, token);
                try
                {
                    if (backup.Layout.HasStock)
                        await PublicTemplateSnapshot.ReadAsync(connection, transaction, token);
                    else
                        await PublicTemplateSnapshot.UpgradeToE21Async(connection, transaction, token);
                }
                catch (PublicTemplateProductBlockRequiredException) when (backup.Layout.FormatVersion == 1)
                {
                    throw new RestoreRejected(DatabaseRestoreStatus.ProductBlockRequired);
                }
                catch (PublicTemplateException) { throw new RestoreRejected(DatabaseRestoreStatus.InvalidPublicTemplates); }
                await database.CheckProfileAsync(token);
                string after = await database.FingerprintAsync(token);
                string xid = await database.GetXidAsync(token);
                observe?.Invoke(DatabaseRestoreStage.BeforeCommit);
                token.ThrowIfCancellationRequested();

                var candidate = new RestorePending(id, target, xid, before, after);
                files.SavePending(candidate);
                pending = candidate;
                keepClosed = true;
                if (commit == null) await transaction.CommitAsync(token);
                else await commit(transaction, token);
            }
            catch (Exception error) when (pending != null && ExpectedFailure(error))
            {
                // [Комментарий ИИ-агента]: Исход определяется после закрытия исходного соединения, без повтора COMMIT.
            }

            var outcome = await ReconcileAsync(pending, settings);
            if (outcome == DatabaseRestoreStatus.RolledBack) keepClosed = false;
            if (outcome == DatabaseRestoreStatus.Indeterminate) maintenance.MarkUnresolved();
            if (outcome != DatabaseRestoreStatus.Restored) return new(outcome, safety);

            // [Комментарий ИИ-агента]: Текущий worker остаётся закрытым до управляемого перезапуска, включая время отправки ответа.
            return restart.TryRequest(requestRestart) == RestartRequestResult.Accepted
                ? new(DatabaseRestoreStatus.Restored, safety)
                : new(DatabaseRestoreStatus.RestartUnavailable, safety);
        }
        catch (RestoreRejected error) { return new(error.Status, safety); }
        catch (OperationCanceledException) { return new(DatabaseRestoreStatus.Cancelled, safety); }
        catch (PostgresException error)
        {
            return new(error.SqlState == "55P03" ? DatabaseRestoreStatus.LockConflict : DatabaseRestoreStatus.DatabaseFailed,
                safety, error.SqlState);
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            if (keepClosed) maintenance.MarkUnresolved();
            return new(keepClosed ? DatabaseRestoreStatus.Indeterminate : DatabaseRestoreStatus.DatabaseFailed, safety);
        }
        finally
        {
            lock (safetyAccess) activeSafety = null;
            if (!keepClosed) maintenance.Reopen();
        }
    }

    internal async Task<bool> RecoverBeforeStartupAsync()
    {
        var drain = maintenance.TryClose();
        if (drain == null) return false;
        await drain;
        bool ready = false;
        try
        {
            var pending = files.ReadPending();
            files.CleanAbandonedPartials();
            if (pending == null) return ready = true;
            return ready = await ReconcileAsync(pending, Settings()) is
                DatabaseRestoreStatus.Restored or DatabaseRestoreStatus.RolledBack;
        }
        catch (Exception error) when (ExpectedFailure(error)) { return false; }
        finally
        {
            if (ready) maintenance.Reopen();
            else maintenance.MarkUnresolved();
        }
    }

    private async Task<DatabaseRestoreStatus> ReconcileAsync(RestorePending record, NpgsqlConnectionStringBuilder settings)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        try
        {
            // [Комментарий ИИ-агента]: Для проверки исхода целевые данные и sequence читаются через новое соединение.
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            var database = new RestoreDatabase(connection, transaction);
            if (await database.LockAsync(token, allowLegacy: true) != record.Target) return DatabaseRestoreStatus.Indeterminate;
            string status = await database.XidStatusAsync(record.Xid, token);
            if (status is not ("committed" or "aborted")) return DatabaseRestoreStatus.Indeterminate;
            await database.CheckProfileAsync(token);
            await using var safety = files.OpenSafety(record.SafetyId);
            string expected = status == "committed" ? record.After : record.Before;
            if (safety.Length == 0 || await database.FingerprintAsync(token) != expected)
                return DatabaseRestoreStatus.Indeterminate;
            await transaction.RollbackAsync(token);
            // [Комментарий ИИ-агента]: После подтверждённого COMMIT удаляем готовые фиды до снятия маркера и допуска запросов.
            if (status == "committed")
                FeedStorage.ClearAfterRestore(contentRoot);
            files.ClearPending();
            return status == "committed" ? DatabaseRestoreStatus.Restored : DatabaseRestoreStatus.RolledBack;
        }
        catch (Exception error) when (ExpectedFailure(error)) { return DatabaseRestoreStatus.Indeterminate; }
    }

    private NpgsqlConnectionStringBuilder Settings() => new(getConnectionString())
    {
        Pooling = false, Multiplexing = false, Enlist = false, IncludeErrorDetail = false, LogParameters = false,
        SearchPath = "public,pg_catalog", ApplicationName = "StoreCMS.DatabaseRestore", Timeout = 5, CommandTimeout = 60,
        Options = "-c statement_timeout=60000 -c lock_timeout=1500 -c idle_in_transaction_session_timeout=300000 -c synchronous_commit=on"
    };

    private static bool ExpectedFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidOperationException
        or ArgumentException or NpgsqlException or JsonException or TimeoutException or OperationCanceledException or RestoreRejected;
}
