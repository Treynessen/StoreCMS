using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Treynessen.Hosting;
using Treynessen.Database.Backup;
using Treynessen.LogManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        using var journal = new TechnicalJournal();
        var supervised = Environment.GetEnvironmentVariable(WorkerProtocol.ManagedWorkerEnvironment) == "1"
            && Console.IsInputRedirected;
        Environment.SetEnvironmentVariable(WorkerProtocol.ManagedWorkerEnvironment, null);
        using var control = supervised ? Console.OpenStandardInput() : null;
        if (control != null)
            _ = EngineRestart.WatchSupervisorAsync(control, cancellation);
        using var terminate = OperatingSystem.IsWindows() ? null :
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                cancellation.Cancel();
            });
        var phase = Operation.BuildHost;
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            journal.Record("StoreCMS.Startup", LogLevel.Information, default,
                new TechnicalEvent(TechnicalCode.Starting, Operation.BuildHost), durableStartupSignal: true);
            using var host = CleanupHost.Create(CmsStartup.CreateHostBuilder(args, journal, supervised).Build());
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var restart = host.Services.GetRequiredService<EngineRestart>();
            bool readyToServe = false;
            using var ready = lifetime.ApplicationStarted.Register(() =>
            {
                if (readyToServe)
                    journal.Record("StoreCMS.Startup", LogLevel.Information, default,
                        new TechnicalEvent(TechnicalCode.Ready, Operation.StartHost));
            });
            using var stopping = lifetime.ApplicationStopping.Register(() => phase = Operation.StopHost);
            phase = Operation.Install;
            if (await host.Services.GetRequiredService<DatabaseRestoreService>().RecoverBeforeStartupAsync())
            {
                await CmsStartup.InitializeAsync(host.Services, cancellation.Token);
                readyToServe = true;
            }
            else
                Console.Error.WriteLine("StoreCMS: обслуживание закрыто до подтверждения результата восстановления.");
            // [Комментарий ИИ-агента]: Установка подтверждается до открытия HTTP и запуска фоновой службы.
            phase = Operation.StartHost;
            await Microsoft.Extensions.Hosting.HostingAbstractionsHostExtensions.RunAsync(host, cancellation.Token);
            journal.Record("StoreCMS.Startup", LogLevel.Information, default,
                new TechnicalEvent(TechnicalCode.Stopped, Operation.StopHost));
            return restart.IsRequested && !cancellation.IsCancellationRequested
                ? WorkerProtocol.RestartExitCode : 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error)
        {
            var data = TechnicalLog.WithFailureContext(new TechnicalEvent(TechnicalCode.StartupFailed, phase), error);
            if (error is CmsStartupException startupError
                && Enum.TryParse<StartupReason>(startupError.Code.Split('/')[0], out var reason) && Enum.IsDefined(reason))
                data = data with { Reason = reason };
            journal.Record("StoreCMS.Startup", LogLevel.Critical, default, data, error, durableStartupSignal: true);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}
