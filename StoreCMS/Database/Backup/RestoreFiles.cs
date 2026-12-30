using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Treynessen.Security.Installation;

namespace Treynessen.Database.Backup;

internal sealed record RestorePending(Guid SafetyId, RestoreDatabase.Target Target, string Xid, string Before, string After);
internal sealed record SafetyBackupInfo(string Id, DateTime CreatedUtc, long Bytes, bool IsProtected);
internal enum SafetyDeletion { Deleted, Missing, Protected }

internal sealed class RestoreFiles(string contentRoot)
{
    internal const string DirectoryName = "DatabaseRestore";
    private const string PendingName = "pending.json";
    private const string Prefix = "restore-";
    internal const int SafetyLimit = 8;

    private string Root => Path.Combine(contentRoot, "App_Data", DirectoryName);

    internal RestorePending ReadPending()
    {
        if (!Exists(Root)) return null;
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        string path = Path.Combine(directory, PendingName);
        if (!Exists(path)) return null;
        BackupFiles.RejectLink(path);
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 4096) throw new InvalidDataException();
        var record = JsonSerializer.Deserialize<RestorePending>(file);
        if (record == null || record.SafetyId == Guid.Empty || record.Target == null ||
            !long.TryParse(record.Target.Cluster, out _) || record.Target.DatabaseOid <= 0 ||
            !ulong.TryParse(record.Xid, out _) || !IsDigest(record.Before) || !IsDigest(record.After))
            throw new InvalidDataException();
        return record;
    }

    private static bool IsDigest(string value) =>
        value?.Length == 64 && value.All(c => char.IsAsciiHexDigitLower(c));

    internal async Task CreateSafetyAsync(Guid id, NpgsqlConnection connection, NpgsqlTransaction transaction,
        InstallationCatalog catalog, InstallationData data, CancellationToken token)
    {
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        if (Directory.EnumerateFiles(directory, Prefix + "*.json").Count(IsSafetyName) >= SafetyLimit)
            throw new RestoreRejected(DatabaseRestoreStatus.SafetyUnavailable);
        string path = Path.Combine(directory, FileName(id));
        string temporary = Path.ChangeExtension(path, ".partial");
        try
        {
            await using (var file = BackupFiles.OpenWrite(temporary, durable: true))
            {
                using var output = new BackupJsonWriter(file, DatabaseBackupExporter.MaxFileBytes);
                await DatabaseBackupExporter.WriteSnapshotAsync(output, connection, transaction, DateTime.UtcNow,
                    data.Markers.Single().Version, catalog.Facts["migrationHistory"]!, token);
                await file.FlushAsync(token);
                var report = new BackupValidationReport { FileBytes = file.Length };
                DatabaseBackupValidator.ReadSnapshot(file, report, token);
                if (report.Integrity != BackupIntegrity.Verified)
                    throw new RestoreRejected(DatabaseRestoreStatus.SafetyUnavailable);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    internal Stream OpenSafety(Guid id)
    {
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        string path = Path.Combine(directory, FileName(id));
        BackupFiles.RejectLink(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
    }

    internal SafetyBackupInfo[] ListSafety(Guid? active)
    {
        if (!Exists(Root)) return [];
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        Guid? pending = ReadPending()?.SafetyId;
        return new DirectoryInfo(directory).EnumerateFiles(Prefix + "*.json")
            .Where(file => IsSafetyName(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(file =>
            {
                var id = Guid.ParseExact(Path.GetFileNameWithoutExtension(file.Name).AsSpan(Prefix.Length), "N");
                return new SafetyBackupInfo(id.ToString("N"), file.LastWriteTimeUtc, file.Length, id == active || id == pending);
            }).OrderByDescending(file => file.CreatedUtc).ToArray();
    }

    internal SafetyDeletion DeleteSafety(Guid id, Guid? active)
    {
        if (id == active || ReadPending()?.SafetyId == id) return SafetyDeletion.Protected;
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        string path = Path.Combine(directory, FileName(id));
        if (!Exists(path)) return SafetyDeletion.Missing;
        BackupFiles.RejectLink(path);
        File.Delete(path);
        return SafetyDeletion.Deleted;
    }

    internal void SavePending(RestorePending record)
    {
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, DirectoryName);
        string temporary = Path.Combine(directory, PendingName + ".partial");
        try
        {
            using (var file = BackupFiles.OpenWrite(temporary, durable: true))
            {
                JsonSerializer.Serialize(file, record);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path.Combine(directory, PendingName));
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    internal void ClearPending() => File.Delete(Path.Combine(Root, PendingName));

    internal void CleanAbandonedPartials()
    {
        Clean(DirectoryName, Prefix, includePending: true);
        Clean("DatabaseBackupValidation", "storecms-v1-", includePending: false);
    }

    private void Clean(string directoryName, string prefix, bool includePending)
    {
        if (!Exists(Path.Combine(contentRoot, "App_Data", directoryName))) return;
        string directory = BackupFiles.PreparePrivateDirectory(contentRoot, directoryName);
        foreach (var path in Directory.EnumerateFiles(directory, "*.partial"))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            bool owned = name == PendingName && includePending ||
                name.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);
            if (owned && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) File.Delete(path);
        }
    }

    private static bool IsSafetyName(string path) =>
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path).AsSpan(Prefix.Length), "N", out _);

    private static string FileName(Guid id) => Prefix + id.ToString("N") + ".json";

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
