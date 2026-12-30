using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Treynessen.Database.Backup;

internal enum BackupIntegrity { NotChecked, Mismatch, Verified }
internal enum BackupValidationIssue
{
    None, Busy, Size, Deadline, Files, Json, Structure, Format, Profile, Migrations, Value,
    Count, PrimaryKey, UniqueKey, ForeignKey, Sequence, Installation, Authentication, Integrity
}

internal sealed record BackupValidationDiagnostic(BackupValidationIssue Code, string Message);

internal sealed record BackupValidationResult(
    DateTime? CreatedUtc, int? FormatVersion, string Profile, long FileBytes,
    IReadOnlyDictionary<string, int> TableCounts, long RowCount, BackupIntegrity Integrity,
    BackupValidationDiagnostic Error, int MissingVisitedPages, ValidatedDatabaseBackup File) : IDisposable
{
    internal bool Success => File != null;
    internal int TableCount => TableCounts.Count;
    public void Dispose() => File?.Dispose();
}

internal sealed class ValidatedDatabaseBackup(FileStream file, BackupRestoreLayout layout, Action release) : IDisposable
{
    private Action releaseFile = release;
    internal BackupRestoreLayout Layout => layout;
    internal MemoryMappedFile MapRead() => MemoryMappedFile.CreateFromFile(file, null, 0,
        MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);

    internal ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken token = default) =>
        RandomAccess.ReadAsync(file.SafeFileHandle, buffer, offset, token);

    public void Dispose()
    {
        var cleanup = Interlocked.Exchange(ref releaseFile, null);
        if (cleanup == null) return;
        try { file.Dispose(); }
        finally { cleanup(); }
    }
}

internal sealed class DatabaseBackupValidator(string contentRoot)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    internal async Task<BackupValidationResult> ValidateAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var report = new BackupValidationReport();
        if (!Gate.Wait(0))
            return report.Failure(BackupValidationIssue.Busy, "Другая проверенная копия ещё используется или выполняется проверка.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        var token = deadline.Token;
        FileStream staged = null;
        bool handedOff = false;
        try
        {
            staged = BackupFiles.OpenWrite(BackupFiles.NewPartialPath(BackupFiles.Prepare(contentRoot, validation: true)), validation: true);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = await source.ReadAsync(buffer, token);
                if (read == 0) break;
                report.FileBytes += read;
                if (report.FileBytes > DatabaseBackupExporter.MaxFileBytes)
                    return report.Failure(BackupValidationIssue.Size, "Размер резервной копии превышает 128 МиБ.");
                await staged.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (report.FileBytes == 0)
                return report.Failure(BackupValidationIssue.Size, "Файл резервной копии пуст.");
            await staged.FlushAsync(token);
            ReadSnapshot(staged, report, token);
            token.ThrowIfCancellationRequested();

            var result = report.Result(new ValidatedDatabaseBackup(staged, report.Layout, () => Gate.Release()));
            handedOff = true;
            return result;
        }
        catch (BackupValidationException error)
        {
            return report.Failure(error.Code, error.Message);
        }
        catch (JsonException)
        {
            return report.Failure(BackupValidationIssue.Json, "Некорректный JSON или превышена допустимая глубина.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
        {
            return report.Failure(BackupValidationIssue.Deadline, "Истекло время проверки резервной копии.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return report.Failure(BackupValidationIssue.Files, "Не удалось прочитать или сохранить временную копию.");
        }
        finally
        {
            if (!handedOff)
            {
                try { staged?.Dispose(); }
                finally { Gate.Release(); }
            }
        }
    }

    internal static unsafe void ReadSnapshot(FileStream file, BackupValidationReport report, CancellationToken token)
    {
        using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        using var view = mapping.CreateViewAccessor(0, report.FileBytes, MemoryMappedFileAccess.Read);
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        try
        {
            var bytes = new ReadOnlySpan<byte>(address + view.PointerOffset, checked((int)report.FileBytes));
            new BackupValidationReader(bytes, report, token).Read();
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }
}

internal sealed class BackupValidationReport
{
    internal readonly BackupRestoreLayout Layout = new();
    internal DateTime? CreatedUtc;
    internal int? FormatVersion;
    internal string Profile;
    internal long FileBytes;
    internal BackupIntegrity Integrity;
    internal int MissingVisitedPages;
    internal readonly Dictionary<string, int> Counts = new(StringComparer.Ordinal);
    internal long RowCount;

    internal BackupValidationResult Result(ValidatedDatabaseBackup file = null, BackupValidationDiagnostic error = null) =>
        new(CreatedUtc, FormatVersion, Profile, FileBytes,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, int>(Counts),
            RowCount, Integrity, error, MissingVisitedPages, file);

    internal BackupValidationResult Failure(BackupValidationIssue code, string message) =>
        Result(error: new BackupValidationDiagnostic(code, message));
}

internal sealed class BackupValidationException(BackupValidationIssue code, string message) : Exception(message)
{
    internal BackupValidationIssue Code { get; } = code;
}
