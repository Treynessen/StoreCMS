using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Treynessen.Hosting;

using var stop = new CancellationTokenSource();
using var terminate = OperatingSystem.IsWindows() ? null :
    PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        stop.Cancel();
    });
ConsoleCancelEventHandler cancel = (_, args) =>
{
    args.Cancel = true;
    stop.Cancel();
};
Console.CancelKeyPress += cancel;
try
{
    return await RunWorkersAsync(args, stop.Token);
}
catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
{
    Console.Error.WriteLine($"StoreCMS: ошибка управления рабочим процессом ({error.GetType().Name}).");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancel;
}

static async Task<int> RunWorkersAsync(string[] args, CancellationToken stop)
{
    var launch = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
    };
    launch.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "StoreCMS.dll"));
    foreach (var argument in args)
        launch.ArgumentList.Add(argument);
    launch.Environment[WorkerProtocol.ManagedWorkerEnvironment] = "1";

    var stopRequested = Task.Delay(Timeout.InfiniteTimeSpan, stop);
    while (!stop.IsCancellationRequested)
    {
        using var worker = Process.Start(launch) ?? throw new InvalidOperationException();
        var exited = worker.WaitForExitAsync();
        await Task.WhenAny(exited, stopRequested);
        if (stop.IsCancellationRequested)
        {
            worker.StandardInput.BaseStream.Close();
            try { await exited.WaitAsync(TimeSpan.FromSeconds(75)); }
            catch (TimeoutException)
            {
                Console.Error.WriteLine("StoreCMS: превышено время штатной остановки рабочего процесса.");
                try { worker.Kill(); }
                catch (InvalidOperationException) when (worker.HasExited) { }
                await exited;
                return 1;
            }
            return 0;
        }

        await exited;
        if (worker.ExitCode != WorkerProtocol.RestartExitCode)
            return worker.ExitCode;

        // [Комментарий ИИ-агента]: Следующий worker создаётся после выхода предыдущего и повторной проверки stop.
    }
    return 0;
}
