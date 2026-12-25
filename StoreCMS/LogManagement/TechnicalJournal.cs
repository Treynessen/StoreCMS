using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Sinks.Async;
using Serilog.Sinks.File;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Treynessen.LogManagement;

internal sealed class TechnicalJournal : IDisposable, ILoggingFailureListener, IAsyncLogEventSinkMonitor
{
    private static readonly MessageTemplate JsonLine = new Serilog.Parsing.MessageTemplateParser().Parse("{JsonLine}");
    private readonly Guid startup = Guid.NewGuid();
    private readonly object maintenance = new();
    private readonly TextWriter emergency;
    private readonly int queueSize;
    private readonly long segmentSize;
    private readonly RollingInterval rolling;
    private readonly int retainedFiles;
    private readonly Func<Stream, Stream> testStream;
    private Logger file;
    private Timer timer;
    private IAsyncLogEventSinkInspector inspector;
    private string path;
    private bool disposed;
    private long fileFailures;
    private int fileNeedsReopen;
    private long queueDropsReported;
    private long failuresReported;
    private long nextSample;
    private DateTime lastCheckpoint;

    internal TechnicalJournal(TextWriter emergency = null, int queueSize = 512, long segmentSize = 8 * 1024 * 1024,
        RollingInterval rolling = RollingInterval.Day, int retainedFiles = 30, Func<Stream, Stream> testStream = null)
    {
        this.emergency = emergency ?? Console.Error;
        this.queueSize = queueSize;
        this.segmentSize = segmentSize;
        this.rolling = rolling;
        this.retainedFiles = retainedFiles;
        this.testStream = testStream;
    }

    internal void Attach(string root)
    {
        lock (maintenance)
        {
            if (disposed || timer != null) return;
            path = Path.Combine(root, "App_Data", "logs", "storecms-.jsonl");
            TryOpen();
            timer = new Timer(Check, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }
    }

    private void TryOpen()
    {
        try
        {
            string directory = Path.GetDirectoryName(path);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            // [Комментарий ИИ-агента]: Файл открывает rolling sink на потоке записи; недоступный каталог проверяется снова таймером.
            file = new LoggerConfiguration().MinimumLevel.Verbose()
                .WriteTo.Async(queue => queue.Fallible(target => target.File(new RawJsonFormatter(), path,
                    fileSizeLimitBytes: segmentSize, rollingInterval: rolling, rollOnFileSizeLimit: true,
                    retainedFileCountLimit: retainedFiles, retainedFileTimeLimit: TimeSpan.FromDays(30),
                    buffered: true, flushToDiskInterval: TimeSpan.FromSeconds(5), hooks: new FileHooks(this)),
                    this), bufferSize: queueSize, blockWhenFull: false, monitor: this)
                .CreateLogger();
        }
        catch (Exception error)
        {
            OnLoggingFailed(this, LoggingFailureKind.Permanent, null, null, error);
        }
    }

    internal void Record(string category, LogLevel level, EventId eventId, TechnicalEvent data, Exception error = null,
        RequestLogScope request = null, Guid? job = null, bool durableStartupSignal = false)
    {
        try
        {
            string line = TechnicalJson.Create(category, level, eventId, data, error, startup, request, job);
            Logger destination = Volatile.Read(ref file);
            if (durableStartupSignal)
                WriteEmergency(line);
            destination?.Write(new LogEvent(DateTimeOffset.UtcNow, (LogEventLevel)level, null, JsonLine,
                new[] { new LogEventProperty("JsonLine", new ScalarValue(line)) }));
        }
        catch (Exception)
        {
            if (TakeSample()) Report(TechnicalCode.NormalizationFailed, LogLevel.Error);
        }
    }

    private void Check(object state)
    {
        lock (maintenance)
        {
            if (disposed) return;
            Summarize();
            if (file == null) TryOpen();
            DateTime day = DateTime.Now.Date;
            if (lastCheckpoint == day) return;
            lastCheckpoint = day;
            Record("StoreCMS.Logging", LogLevel.Information, default,
                new TechnicalEvent(TechnicalCode.StorageCheckpoint, Operation.WriteJournal));
        }
    }

    private void Summarize()
    {
        long drops = inspector?.DroppedMessagesCount ?? queueDropsReported;
        if (drops > queueDropsReported)
        {
            Report(TechnicalCode.QueueOverflow, LogLevel.Warning, drops - queueDropsReported);
            queueDropsReported = drops;
        }
        long currentFailures = Interlocked.Read(ref fileFailures);
        if (currentFailures > failuresReported)
        {
            Report(TechnicalCode.FileChannelFailure, LogLevel.Error, currentFailures - failuresReported);
            failuresReported = currentFailures;
        }
    }

    private bool TakeSample()
    {
        long seen = Interlocked.Read(ref nextSample);
        long now = Environment.TickCount64;
        return (seen == 0 || seen <= now) &&
            Interlocked.CompareExchange(ref nextSample, now + 60_000, seen) == seen;
    }

    private void Report(TechnicalCode code, LogLevel level, long? count = null, Exception error = null) =>
        WriteEmergency(TechnicalJson.Create("StoreCMS.Logging", level, default,
            new TechnicalEvent(code, Operation.WriteJournal, Count: count), error, startup));

    private void WriteEmergency(string line)
    {
        try { emergency.WriteLine(line); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void OnLoggingFailed(object sender, LoggingFailureKind kind, string message,
        IReadOnlyCollection<LogEvent> events, Exception exception)
    {
        Interlocked.Add(ref fileFailures, Math.Max(1, events?.Count ?? 0));
        Interlocked.Exchange(ref fileNeedsReopen, 1);
        if (!TakeSample()) return;
        Report(TechnicalCode.FileChannelFailure, LogLevel.Error, error: exception);
        if (events == null) return;
        foreach (LogEvent item in events)
            if (item.Level >= LogEventLevel.Error && item.Properties["JsonLine"] is ScalarValue { Value: string line })
            {
                WriteEmergency(line);
                break;
            }
    }

    public void StartMonitoring(IAsyncLogEventSinkInspector value) => inspector = value;
    public void StopMonitoring(IAsyncLogEventSinkInspector value) { }

    public void Dispose()
    {
        Logger sink;
        lock (maintenance)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
            sink = Interlocked.Exchange(ref file, null);
        }
        try { sink?.Dispose(); }
        catch (Exception error) { OnLoggingFailed(this, LoggingFailureKind.Final, null, null, error); }
        Summarize();
    }

    private sealed class RawJsonFormatter : ITextFormatter
    {
        public void Format(LogEvent logEvent, TextWriter output) =>
            output.WriteLine((string)((ScalarValue)logEvent.Properties["JsonLine"]).Value);
    }

    private sealed class FileHooks(TechnicalJournal journal) : FileLifecycleHooks
    {
        public override Stream OnFileOpened(string path, Stream underlyingStream, System.Text.Encoding encoding)
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            if (Interlocked.Exchange(ref journal.fileNeedsReopen, 0) != 0)
                journal.Report(TechnicalCode.FileChannelReopened, LogLevel.Information);
            return journal.testStream?.Invoke(underlyingStream) ?? underlyingStream;
        }
    }
}

internal sealed class TechnicalLoggerProvider(TechnicalJournal journal, bool ownsJournal) : ILoggerProvider, ISupportExternalScope
{
    private readonly TechnicalJournal target = journal;
    private readonly ConcurrentDictionary<(TechnicalCode, FailureStage), RateWindow> limits = new();
    private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName) => new Adapter(this, categoryName);
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;
    public void Dispose() { if (ownsJournal) target.Dispose(); }

    private sealed class RateWindow
    {
        private readonly object sync = new();
        private long minute = -1;
        private long seen;
        internal bool Allow(long currentMinute, out long suppressed)
        {
            lock (sync)
            {
                suppressed = 0;
                if (minute != currentMinute)
                {
                    suppressed = Math.Max(0, seen - 5);
                    minute = currentMinute;
                    seen = 0;
                }
                return ++seen <= 5;
            }
        }
    }

    private sealed class Adapter(TechnicalLoggerProvider owner, string category) : ILogger
    {
        private readonly bool ef = category.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal);
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => owner.scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and <= LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            TechnicalEvent data = state as TechnicalEvent;
            if (data == null && logLevel < LogLevel.Warning) return;
            if (exception != null && category == "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware" && eventId.Id == 1) return;
            if (ef && category.EndsWith(".Database.Command", StringComparison.Ordinal) && logLevel < LogLevel.Error) return;
            var context = new EventScopes();
            owner.scopes.ForEachScope(static (scope, value) =>
            {
                if (scope is RequestLogScope request) value.Request = request;
                if (scope is JobLogScope job) value.Job = job.Id;
            }, context);

            // [Комментарий ИИ-агента]: Контекст ошибки EF в запросе фиксирует граница операции, которая знает итог ответа.
            if (ef && (context.Request != null || context.Job.HasValue) && exception != null) return;
            if (ef && category.EndsWith(".Database.Command", StringComparison.Ordinal) && (context.Request != null || context.Job.HasValue)) return;
            if (data?.CoversResponse == true && context.Request != null) context.Request.FailureRecorded = true;
            if (data?.Code is TechnicalCode.SlowRequest or TechnicalCode.SlowDatabaseCommand or TechnicalCode.ConfigurationFallback
                or TechnicalCode.VisitorStatisticsFailed or TechnicalCode.AdminConflict or TechnicalCode.ImageRejected
                or TechnicalCode.ImageFailed or TechnicalCode.ImageRevisionInvalid or TechnicalCode.ChunkRenderFailed or TechnicalCode.ProductBlockRenderFailed)
            {
                var rate = owner.limits.GetOrAdd((data.Code, data.Stage), static _ => new RateWindow());
                if (!rate.Allow(Environment.TickCount64 / 60_000, out long suppressed)) return;
                if (suppressed > 0) data = data with { Suppressed = suppressed };
            }
            owner.target.Record(category, logLevel, eventId, data, exception, context.Request, context.Job);
        }

        private sealed class EventScopes
        {
            internal RequestLogScope Request;
            internal Guid? Job;
        }
    }
}
