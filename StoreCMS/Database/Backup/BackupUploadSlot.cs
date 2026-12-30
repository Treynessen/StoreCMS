using System;
using System.Threading;

namespace Treynessen.Database.Backup;

internal sealed class BackupUploadSlot : IDisposable
{
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private readonly object sync = new();
    private readonly Timer timer;
    private Attempt current;
    private bool disposed;

    public BackupUploadSlot() => timer = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);

    internal sealed class Attempt(Guid id, int userId, string session)
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal Guid Id { get; } = id;
        internal int UserId { get; } = userId;
        internal string Session { get; } = session;
        internal BackupValidationResult File;
        internal long ExpiresAtMs;
    }

    internal Attempt Begin(Guid id, int userId, string session)
    {
        lock (sync)
        {
            Expire();
            if (disposed) return null;
            if (current != null)
            {
                if (current.File == null || current.UserId != userId || current.Id == id) return null;
                Release();
            }
            return current = new Attempt(id, userId, session);
        }
    }

    internal bool Publish(Attempt attempt, BackupValidationResult file)
    {
        lock (sync)
        {
            if (disposed || current != attempt || attempt.Cancellation.IsCancellationRequested) return false;
            attempt.File = file;
            attempt.ExpiresAtMs = Environment.TickCount64 + (long)Retention.TotalMilliseconds;
            timer.Change(Retention, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    internal void End(Attempt attempt)
    {
        lock (sync)
        {
            if (current == attempt && attempt.File == null) Release();
        }
    }

    internal void Cancel(Guid id, int userId, string session)
    {
        lock (sync)
        {
            if (!Matches(id, userId, session)) return;
            if (current.File != null) Release();
            else current.Cancellation.Cancel();
        }
    }

    internal BackupValidationResult Take(Guid id, int userId, string session)
    {
        lock (sync)
        {
            Expire();
            if (!Matches(id, userId, session) || current.File == null) return null;
            var result = current.File;
            current.File = null;
            Release();
            return result;
        }
    }

    private bool Matches(Guid id, int userId, string session) =>
        current?.Id == id && current.UserId == userId && string.Equals(current.Session, session, StringComparison.Ordinal);

    private void Expire()
    {
        lock (sync)
        {
            if (current?.File == null) return;
            long remaining = current.ExpiresAtMs - Environment.TickCount64;
            if (remaining <= 0) Release();
            else timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
        }
    }

    private void Release()
    {
        var old = current;
        current = null;
        old.Cancellation.Dispose();
        old.File?.Dispose();
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            timer.Dispose();
            if (current == null) return;
            if (current.File != null) Release();
            else current.Cancellation.Cancel();
        }
    }
}
