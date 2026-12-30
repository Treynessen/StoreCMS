#nullable enable

using System;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Treynessen.Database.Backup;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using Treynessen.Database.Interfaces;
using Treynessen.Hosting;
using Treynessen.Feeds;
using Treynessen.LogManagement;
using Treynessen.Security.Installation;
using Treynessen.Security.Installation.Automatic;

namespace Treynessen.TemplatesManagement.PublicTemplates;

internal sealed class PublicTemplateCatalog(DatabaseMaintenance maintenance, FeedStorage? feedStorage = null)
{
    private PublicTemplateSnapshot? current;

    internal PublicTemplateSnapshot Current => Volatile.Read(ref current)
        ?? throw new InvalidOperationException("Снимок публичных шаблонов не загружен.");

    internal async Task LoadAsync(string connectionString, CancellationToken token)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, Multiplexing = false, Enlist = false, IncludeErrorDetail = false, LogParameters = false,
            SearchPath = "public,pg_catalog", ApplicationName = "StoreCMS.PublicTemplates", Timeout = 5, CommandTimeout = 30,
            Options = "-c statement_timeout=30000 -c lock_timeout=1500 -c synchronous_commit=on"
        };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await PostgreSqlConnectionIdentity.VerifyAsync(connection, transaction, token);
        var loaded = await PublicTemplateSnapshot.ReadAsync(connection, transaction, token);
        await transaction.RollbackAsync(token);
        Volatile.Write(ref current, loaded);
    }

    internal static async Task LockSourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var locked = new NpgsqlCommand("""
            LOCK TABLE public."Templates", public."Chunks", public."ProductBlock", public."Feeds"
            IN SHARE ROW EXCLUSIVE MODE NOWAIT
            """, connection, transaction);
        await locked.ExecuteNonQueryAsync(token);
    }

    internal async Task<IActionResult> EditAsync(CMSDatabase db, HttpContext context, string connectionString, Func<IActionResult> mutate)
    {
        var admission = context.Features.Get<DatabaseMaintenance.WorkLease>();
        var drain = maintenance.TryClose(admission);
        if (drain == null)
            return Error(409, "Выполняется другое изменение шаблонов или восстановление базы. Повторите сохранение.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        bool keepClosed = false;
        try
        {
            await drain.WaitAsync(token);
            var prior = Current;
            context.Features.Set(new PublicTemplateEdit(prior));
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var observerSettings = PostgreSqlInstallationValidator.CreateReadOnlySettings(connectionString);
            PublicTemplateSnapshot? updated = null;
            (DateTime StartedUtc, long DatabaseOid)? target = null;
            string? xid = null;
            IActionResult? response = null;
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                var postgresTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
                await LockSourcesAsync(connection, postgresTransaction, token);

                response = mutate();
                if (response is IStatusCodeActionResult { StatusCode: >= 400 }) return response;
                updated = await PublicTemplateSnapshot.ReadAsync(connection, postgresTransaction, token);
                var database = new RestoreDatabase(connection, postgresTransaction);
                target = await ReadTargetAsync(connection, postgresTransaction, token);
                xid = await database.GetXidAsync(token);
                token.ThrowIfCancellationRequested();
                keepClosed = true;
                await transaction.CommitAsync(token);
            }
            catch (Exception error) when (keepClosed && IsStorageFailure(error))
            {
                // [Комментарий ИИ-агента]: Исход исходной транзакции проверяется после закрытия соединения, без повторного COMMIT.
                var outcome = await ObserveAsync(observerSettings.ConnectionString, target!.Value, xid!, prior, updated!);
                if (outcome == "aborted")
                {
                    keepClosed = false;
                    return Error(409, "Изменение отменено PostgreSQL. Повторите сохранение.");
                }
                if (outcome != "committed")
                {
                    maintenance.MarkUnresolved();
                    return Error(503, "Фиксация изменения не подтверждена. Проверьте состояние базы перед продолжением работы.");
                }
            }

            feedStorage?.Invalidate(prior, updated!);
            Volatile.Write(ref current, updated);
            keepClosed = false;
            return response!;
        }
        catch (PublicTemplateException error) { return Error(422, error.Message); }
        catch (Exception error) when (IsStorageFailure(error))
        {
            return Error(503, "Не удалось сохранить изменение шаблона. Проверьте доступность базы.");
        }
        finally
        {
            context.Features.Set<PublicTemplateEdit>(null);
            if (!keepClosed) maintenance.Reopen();
        }
    }

    private static async Task<string?> ObserveAsync(string connectionString, (DateTime StartedUtc, long DatabaseOid) target, string xid,
        PublicTemplateSnapshot prior, PublicTemplateSnapshot updated)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var database = new RestoreDatabase(connection, transaction);
            if (await ReadTargetAsync(connection, transaction, token) != target) return null;
            string status = await database.XidStatusAsync(xid, token);
            var expected = status == "committed" ? updated : status == "aborted" ? prior : null;
            var actual = await PublicTemplateSnapshot.ReadAsync(connection, transaction, token);
            return expected != null && expected.SameData(actual) ? status : null;
        }
        catch (Exception error) when (IsStorageFailure(error) || error is PublicTemplateException or RestoreRejected)
        {
            return null;
        }
    }

    private static async Task<(DateTime StartedUtc, long DatabaseOid)> ReadTargetAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pg_catalog.pg_postmaster_start_time(), oid::bigint
            FROM pg_catalog.pg_database WHERE datname=current_database()
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Не удалось подтвердить текущую базу.");
        return (reader.GetDateTime(0), reader.GetInt64(1));
    }

    private static bool IsStorageFailure(Exception error) => error is NpgsqlException or IOException or
        UnauthorizedAccessException or DbUpdateException or InvalidOperationException or OperationCanceledException or TimeoutException;

    private static ObjectResult Error(int status, string message) =>
        new(new { error = "public_template_edit", message }) { StatusCode = status };
}

internal sealed class PublicTemplateEdit(PublicTemplateSnapshot prior)
{
    private readonly PublicTemplateSnapshot snapshot = prior;

    internal static void Validate(HttpContext context, ITemplate item)
    {
        if (context.Features.Get<PublicTemplateEdit>() is not { } edit) return;
        var row = new PublicTemplateSource(item.ID, item.Name, item.TemplateSource, item.TemplatePath);
        var snapshot = edit.snapshot;
        if (item is Chunk)
            PublicTemplateSnapshot.Build(snapshot.Templates, snapshot.Chunks.Where(x => x.Id != row.Id).Append(row), snapshot.ProductBlockSource, snapshot.FeedSources);
        else
            PublicTemplateSnapshot.Build(snapshot.Templates.Where(x => x.Id != row.Id).Append(row), snapshot.Chunks, snapshot.ProductBlockSource, snapshot.FeedSources);
    }

    internal static void ValidateProductBlock(HttpContext context, string source)
    {
        if (context.Features.Get<PublicTemplateEdit>() is not { } edit) return;
        if (string.IsNullOrWhiteSpace(source) || source.Contains('\0'))
            throw new PublicTemplateException("Введите непустой исходник товарного блока.");
        PublicTemplateSnapshot.Build(edit.snapshot.Templates, edit.snapshot.Chunks, source, edit.snapshot.FeedSources);
    }
}
