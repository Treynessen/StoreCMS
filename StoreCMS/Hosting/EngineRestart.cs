using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Http;

namespace Treynessen.Hosting;

internal enum RestartRequestResult
{
    Accepted,
    AlreadyRequested,
    Unavailable,
    NotRunning
}

internal sealed class EngineRestart(bool supervised, IHostApplicationLifetime lifetime)
{
    private int requested;

    internal const string GenerationHeader = "X-StoreCMS-Engine-Generation";
    internal string Generation { get; } = Guid.NewGuid().ToString("N");
    internal bool HasPendingRequest => Volatile.Read(ref requested) != 0;
    internal bool CanRequest => supervised && !HasPendingRequest && lifetime.ApplicationStarted.IsCancellationRequested &&
        !lifetime.ApplicationStopping.IsCancellationRequested;
    internal bool IsRequested => Volatile.Read(ref requested) == 2;

    // [Комментарий ИИ-агента]: Запрос резервируется до ответа, а остановка начинается в вызове после его отправки.
    internal RestartRequestResult TryRequest(Action<Action> afterResponse)
    {
        if (!supervised)
            return RestartRequestResult.Unavailable;
        if (HasPendingRequest)
            return RestartRequestResult.AlreadyRequested;
        if (!lifetime.ApplicationStarted.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
            return RestartRequestResult.NotRunning;
        if (Interlocked.CompareExchange(ref requested, 1, 0) != 0)
            return RestartRequestResult.AlreadyRequested;

        afterResponse(() =>
        {
            if (Interlocked.CompareExchange(ref requested, 2, 1) == 1) lifetime.StopApplication();
        });
        return RestartRequestResult.Accepted;
    }

    internal static void AfterResponseOrDisconnect(HttpContext context, Action stop)
    {
        // [Комментарий ИИ-агента]: После подтверждённого COMMIT разрыв HTTP или отсутствие OnCompleted не удерживает старый worker.
        _ = StopAfterResponseBudgetAsync(context.RequestAborted, stop);
        try
        {
            context.Response.OnCompleted(() =>
            {
                stop();
                return Task.CompletedTask;
            });
        }
        catch (InvalidOperationException) { }
    }

    private static async Task StopAfterResponseBudgetAsync(CancellationToken disconnected, Action stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), disconnected); }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
        stop();
    }

    internal static async Task WatchSupervisorAsync(Stream control, CancellationTokenSource shutdown)
    {
        // [Комментарий ИИ-агента]: Родитель держит stdin открытым. EOF означает внешний stop или выход родителя.
        try
        {
            var buffer = new byte[1];
            while (await control.ReadAsync(buffer, shutdown.Token) != 0) { }
        }
        catch (IOException) { }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
        catch (ObjectDisposedException) { return; }

        try { await shutdown.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }
}
