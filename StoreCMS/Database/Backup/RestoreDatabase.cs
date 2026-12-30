using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using Treynessen.Database.Entities;
using Treynessen.Security;
using Treynessen.Security.Installation;
using Treynessen.Security.Installation.Automatic;

namespace Treynessen.Database.Backup;

internal sealed class RestoreDatabase(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    internal sealed record Target(string Cluster, long DatabaseOid);
    private static readonly IReadOnlyList<BackupSchema.Table> Tables = BackupSchema.Tables;
    private static readonly string[] Identities = [.. Tables.Where(t => t.HasSequence).Select(t => t.Name), "ConnectedUsers"];
    private static readonly string[] Relations = [.. Tables.Select(t => t.Name).Append("ConnectedUsers").Append("__EFMigrationsHistory")
        .Order(StringComparer.Ordinal)];
    private static readonly int UsersTable = BackupValidationSchema.TableIndex("Users");
    private static readonly int UsualTable = BackupValidationSchema.TableIndex("UsualPages");

    private bool legacy;
    private bool withoutArticle;
    private bool withoutFeeds;
    private bool withoutStock;

    private IEnumerable<BackupSchema.Table> FingerprintTables
    {
        get
        {
            var tables = legacy ? Tables.Take(BackupSchema.LegacyTableCount) : Tables.Where(table => Includes(table.Name));
            return withoutStock ? tables.Select(table => BackupSchema.ForProfile(table, !withoutArticle, false)) : tables;
        }
    }

    internal async Task<Target> LockAsync(CancellationToken token, bool allowLegacy = false)
    {
        await PostgreSqlConnectionIdentity.VerifyAsync(connection, transaction, token);
        legacy = allowLegacy && await ScalarAsync("""SELECT pg_catalog.to_regclass('public."ProductBlock"') IS NULL""", token) is true;
        withoutArticle = allowLegacy && await ScalarAsync("""
            SELECT NOT EXISTS (
                SELECT FROM pg_catalog.pg_attribute
                WHERE attrelid='public."ProductPages"'::regclass
                  AND attname='Article' AND NOT attisdropped)
            """, token) is true;
        withoutFeeds = allowLegacy && await ScalarAsync("""SELECT pg_catalog.to_regclass('public."Feeds"') IS NULL""", token) is true;
        withoutStock = allowLegacy && await ScalarAsync("""
            SELECT NOT EXISTS (
                SELECT FROM pg_catalog.pg_attribute
                WHERE attrelid='public."ProductPages"'::regclass
                  AND attname='InStock' AND NOT attisdropped)
            """, token) is true;
        await ExecuteAsync("LOCK TABLE " + string.Join(", ", Relations.Where(Includes).Select(Relation)) +
            " IN SHARE ROW EXCLUSIVE MODE NOWAIT", token);
        if (await ScalarAsync("""
            SELECT EXISTS (
                SELECT FROM pg_catalog.pg_constraint c
                JOIN pg_catalog.pg_class target ON target.oid=c.confrelid
                JOIN pg_catalog.pg_namespace ns ON ns.oid=target.relnamespace
                JOIN pg_catalog.pg_class referring ON referring.oid=c.conrelid
                JOIN pg_catalog.pg_namespace origin ON origin.oid=referring.relnamespace
                WHERE c.contype='f' AND ns.nspname='public' AND origin.nspname<>'public')
            """, token) is true)
            throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
        return await ReadTargetAsync(token);
    }

    private bool Includes(string table) =>
        (!legacy || table != BackupSchema.ProductBlockTable) && (!withoutFeeds || table != BackupSchema.FeedsTable);

    private async Task<Target> ReadTargetAsync(CancellationToken token)
    {
        await using var command = Command("""
            SELECT (pg_catalog.pg_control_system()).system_identifier::text, oid::bigint
            FROM pg_catalog.pg_database WHERE datname=current_database()
            """);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
        return new(reader.GetString(0), reader.GetInt64(1));
    }

    internal async Task<(InstallationCatalog Catalog, InstallationData Data)> CheckProfileAsync(CancellationToken token)
    {
        var catalog = await PostgreSqlInstallationValidator.ReadCatalogAsync(connection, transaction, "public", token, automatic: true);
        if (InstallationEvaluator.CheckCatalog(catalog, automatic: true, publicTemplates: !legacy,
                productArticle: !withoutArticle, feeds: !withoutFeeds, stock: !withoutStock) != null)
            throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
        var data = await PostgreSqlInstallationValidator.ReadDataAsync(connection, transaction, token, automatic: true, publicTemplates: !legacy, feeds: !withoutFeeds);
        var installation = PostgreSqlInstallationValidator.EvaluateData(data, automatic: true, publicTemplates: !legacy, feeds: !withoutFeeds);
        if (!installation.IsInstalled) throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
        try { await NpgsqlAutomaticInstallationBackend.VerifyReceiptAsync(connection, transaction, installation, token); }
        catch (InvalidOperationException) { throw new RestoreRejected(DatabaseRestoreStatus.Incompatible); }
        return (catalog, data);
    }

    internal async Task LockSequencesAsync(CancellationToken token)
    {
        // [Комментарий ИИ-агента]: CACHE 1 уже проверен манифестом E17. Повтор той же настройки удерживает блокировку от прямых nextval/setval.
        foreach (string name in Identities.Order(StringComparer.Ordinal))
            await ExecuteAsync($"ALTER SEQUENCE {Sequence(name)} CACHE 1", token);
    }

    internal static void Authorize(InstallationData data, BackupInstallation backup, BackupRestoreRows rows,
        int authenticatedUserId, string password, bool crossInstallationConfirmed, CancellationToken token)
    {
        var existing = data.Markers.Single();
        if (existing.SystemUserId != authenticatedUserId ||
            data.Users.Single(user => user.Id == authenticatedUserId).RequirePasswordChange)
            throw new RestoreRejected(DatabaseRestoreStatus.Forbidden);
        if (!crossInstallationConfirmed &&
            !backup.Matches(existing.InitializedUtc, existing.SystemUserId, existing.SystemUserTypeId))
            throw new RestoreRejected(DatabaseRestoreStatus.ConfirmationRequired);

        int start = rows.Start(UsersTable);
        while (rows.Read(Tables[UsersTable], ref start) is { } user)
        {
            token.ThrowIfCancellationRequested();
            if ((int)user[0] != backup.SystemUserId) continue;
            if (SecurityFunctions.VerifyPassword(new User { Password = (string)user[2] }, password)) return;
            break;
        }
        throw new RestoreRejected(DatabaseRestoreStatus.Forbidden);
    }

    internal async Task ConfirmSessionAsync(InstallationData data, int userId, string hash, CancellationToken token)
    {
        var current = data.Users.SingleOrDefault(user => user.Id == userId);
        if (current == null) throw new RestoreRejected(DatabaseRestoreStatus.Forbidden);
        await using var command = Command("""SELECT "LastActionUtc" FROM public."ConnectedUsers" WHERE "UserID"=$1 AND "TokenHash"=$2""");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = userId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = hash });
        if (await command.ExecuteScalarAsync(token) is not DateTime last ||
            AdminSessionPolicy.Instance.IsExpired(new ConnectedUser { LastActionUtc = last },
                new User { IdleTime = checked((uint)current.IdleTime) }, DateTime.UtcNow))
            throw new RestoreRejected(DatabaseRestoreStatus.Forbidden);
    }

    internal async Task<Dictionary<string, int>> PlanSequencesAsync(BackupRestoreLayout layout, CancellationToken token)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var table in Tables.Where(t => t.HasSequence))
        {
            var (last, called) = await ReadSequenceAsync(table.Name, token);
            // [Комментарий ИИ-агента]: Валидатор уже потребовал границу файла выше максимального ID.
            int backupNext = table.Name == BackupSchema.FeedsTable && !layout.HasFeeds ? 1 : layout.Next[table.Name];
            long next = Math.Max(last + (called ? 1 : 0), backupNext);
            if (next is < 1 or > int.MaxValue) throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
            result.Add(table.Name, (int)next);
        }
        return result;
    }

    internal async Task ReplaceAsync(BackupRestoreRows rows, IReadOnlyDictionary<string, int> sequences,
        Action<DatabaseRestoreStage> notify, CancellationToken token)
    {
        var sessions = await ReadSequenceAsync("ConnectedUsers", token);
        await ExecuteAsync($"DELETE FROM {Relation("ConnectedUsers")}", token);
        await ExecuteAsync("""UPDATE public."UsualPages" SET "PreviousPageID"=NULL WHERE "PreviousPageID" IS NOT NULL""", token);
        for (int i = Tables.Count - 1; i >= 0; i--)
            await ExecuteAsync($"DELETE FROM {Relation(Tables[i].Name)}", token);
        notify?.Invoke(DatabaseRestoreStage.Deleted);

        for (int i = 0; i < Tables.Count; i++)
        {
            await InsertAsync(Tables[i], rows, i, token);
            if (i == UsualTable) await SetPageParentsAsync(rows, i, token);
            if (i == UsersTable) notify?.Invoke(DatabaseRestoreStage.UsersInserted);
        }

        foreach (var (table, next) in sequences)
            await ExecuteAsync($"ALTER SEQUENCE {Sequence(table)} RESTART WITH {next.ToString(CultureInfo.InvariantCulture)}", token);
        notify?.Invoke(DatabaseRestoreStage.SequencesRestarted);
        foreach (var (table, next) in sequences)
            if (await ReadSequenceAsync(table, token) != (next, false))
                throw new RestoreRejected(DatabaseRestoreStatus.VerificationFailed);
        if (await ReadSequenceAsync("ConnectedUsers", token) != sessions ||
            await ScalarAsync("""SELECT EXISTS (SELECT FROM public."ConnectedUsers")""", token) is true)
            throw new RestoreRejected(DatabaseRestoreStatus.VerificationFailed);
    }

    private async Task InsertAsync(BackupSchema.Table table, BackupRestoreRows rows, int index, CancellationToken token)
    {
        var names = string.Join(", ", table.Columns.Select(c => Quote(c.Name)));
        var arguments = string.Join(", ", table.Columns.Select((c, i) => Parameter(i, c.Type)));
        string sql = $"INSERT INTO {Relation(table.Name)} ({names}) VALUES ({arguments})";
        int offset = rows.Start(index);
        using var batch = new NpgsqlBatch(connection, transaction);
        int batchBytes = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int start = offset;
            if (rows.Read(table, ref offset) is not { } values) break;
            if (index == UsualTable) values[1] = DBNull.Value;
            var command = new NpgsqlBatchCommand(sql);
            for (int i = 0; i < values.Length; i++)
                AddParameter(command, table.Columns[i].Type, values[i]);
            batch.BatchCommands.Add(command);
            batchBytes += offset - start;
            if (batch.BatchCommands.Count >= 128 || batchBytes >= 512 * 1024)
            {
                await FlushAsync(batch, token);
                batchBytes = 0;
            }
        }
        await FlushAsync(batch, token);
    }

    private async Task SetPageParentsAsync(BackupRestoreRows rows, int index, CancellationToken token)
    {
        int offset = rows.Start(index);
        using var batch = new NpgsqlBatch(connection, transaction);
        while (rows.Read(Tables[index], ref offset) is { } values)
        {
            token.ThrowIfCancellationRequested();
            if (values[1] is not int parent) continue;
            var command = new NpgsqlBatchCommand("""UPDATE public."UsualPages" SET "PreviousPageID"=$1 WHERE "ID"=$2""");
            AddParameter(command, BackupSchema.Kind.Integer, parent);
            AddParameter(command, BackupSchema.Kind.Integer, values[0]);
            batch.BatchCommands.Add(command);
            if (batch.BatchCommands.Count >= 128) await FlushAsync(batch, token);
        }
        await FlushAsync(batch, token);
    }

    internal async Task VerifyValuesAsync(BackupRestoreRows rows, CancellationToken token)
    {
        var textBuffer = new char[4096];
        for (int i = 0; i < Tables.Count; i++)
        {
            var table = Tables[i];
            int offset = rows.Start(i);
            await using var command = Command(table.SelectRows);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            while (await reader.ReadAsync(token))
            {
                var wanted = rows.Read(table, ref offset);
                if (wanted == null) throw new RestoreRejected(DatabaseRestoreStatus.VerificationFailed);
                for (int column = 0; column < wanted.Length; column++)
                {
                    if (await reader.IsDBNullAsync(column, token))
                    {
                        if (wanted[column] == DBNull.Value) continue;
                    }
                    else if (wanted[column] is string expected)
                    {
                        using var text = await reader.GetTextReaderAsync(column, token);
                        if (await TextMatchesAsync(text, expected, textBuffer, token)) continue;
                    }
                    else if (wanted[column] != DBNull.Value &&
                             Equals(wanted[column], await reader.GetFieldValueAsync<object>(column, token)))
                    {
                        continue;
                    }
                    throw new RestoreRejected(DatabaseRestoreStatus.VerificationFailed);
                }
            }
            if (rows.Read(table, ref offset) != null) throw new RestoreRejected(DatabaseRestoreStatus.VerificationFailed);
        }
    }

    internal static async Task<bool> TextMatchesAsync(TextReader actual, string expected, Memory<char> buffer,
        CancellationToken token)
    {
        int offset = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await actual.ReadAsync(buffer, token);
            token.ThrowIfCancellationRequested();
            if (read == 0) return offset == expected.Length;
            if (read > expected.Length - offset ||
                !buffer.Span[..read].SequenceEqual(expected.AsSpan(offset, read)))
                return false;
            offset += read;
        }
    }

    internal async Task<string> FingerprintAsync(CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        foreach (string sql in FingerprintTables.Select(t => t.SelectRows)
                     .Append("SELECT * FROM public.\"ConnectedUsers\" ORDER BY \"ID\"")
                     .Append("SELECT * FROM public.\"__EFMigrationsHistory\" ORDER BY \"MigrationId\"")
                     .Concat(Identities.Where(Includes).Select(name => $"SELECT last_value, is_called FROM {Sequence(name)}")))
        {
            await using var copy = await connection.BeginRawBinaryCopyAsync($"COPY ({sql}) TO STDOUT (FORMAT BINARY)", token);
            int read;
            while ((read = await copy.ReadAsync(buffer, token)) != 0)
                hash.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal async Task<string> GetXidAsync(CancellationToken token) =>
        (string)await ScalarAsync("SELECT pg_catalog.pg_current_xact_id()::text", token);

    internal async Task<string> XidStatusAsync(string xid, CancellationToken token)
    {
        await using var command = Command("SELECT pg_catalog.pg_xact_status($1::xid8)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = xid, NpgsqlDbType = NpgsqlDbType.Text });
        return await command.ExecuteScalarAsync(token) as string;
    }

    private async Task<(long, bool)> ReadSequenceAsync(string table, CancellationToken token)
    {
        await using var command = Command($"SELECT last_value, is_called FROM {Sequence(table)}");
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new RestoreRejected(DatabaseRestoreStatus.Incompatible);
        return (reader.GetInt64(0), reader.GetBoolean(1));
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private static string Relation(string table) => "public." + Quote(table);
    private static string Sequence(string table) => Relation(table + "_ID_seq");

    private NpgsqlCommand Command(string sql) => new(sql, connection, transaction);

    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        await using var command = Command(sql);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<object> ScalarAsync(string sql, CancellationToken token)
    {
        await using var command = Command(sql);
        return await command.ExecuteScalarAsync(token);
    }

    private static async Task FlushAsync(NpgsqlBatch batch, CancellationToken token)
    {
        if (batch.BatchCommands.Count == 0) return;
        await batch.ExecuteNonQueryAsync(token);
        batch.BatchCommands.Clear();
    }

    private static string Parameter(int index, BackupSchema.Kind kind) =>
        "$" + (index + 1).ToString(CultureInfo.InvariantCulture) + (kind switch
        {
            BackupSchema.Kind.LocalTime => "::timestamp",
            BackupSchema.Kind.UtcTime => "::timestamptz",
            _ => ""
        });

    private static void AddParameter(NpgsqlBatchCommand command, BackupSchema.Kind kind, object value)
    {
        var type = kind switch
        {
            BackupSchema.Kind.Integer => NpgsqlDbType.Integer,
            BackupSchema.Kind.BigInt => NpgsqlDbType.Bigint,
            BackupSchema.Kind.Boolean => NpgsqlDbType.Boolean,
            _ => NpgsqlDbType.Text
        };
        if (value is DateTime time) value = BackupJsonWriter.FormatTime(time, kind == BackupSchema.Kind.UtcTime);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = type, Value = value });
    }
}
