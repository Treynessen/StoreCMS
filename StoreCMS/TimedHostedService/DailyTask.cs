using System;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;
using Treynessen.Database.Context;
using Treynessen.LogManagement;
using System.Diagnostics;
using Treynessen.Hosting;

namespace Treynessen
{
    public partial class TimedHostedService : IHostedService, IDisposable
    {
        private void DailyTask(object state)
        {
            using var admission = maintenance?.TryEnter();
            if (maintenance != null && admission == null) return;
            TaskCompletionSource work;
            lock (lifecycleLock)
            {
                if (stopping || activeWork != null) return;
                // [Комментарий ИИ-агента]: Допуск callback и его учёт атомарны относительно перехода в stopping.
                activeWork = work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            var run = new JobLogScope(Guid.NewGuid());
            bool phaseReported = false;
            try
            {
                using var jobBudget = CancellationTokenSource.CreateLinkedTokenSource(cleanupCancellation.Token);
                jobBudget.CancelAfter(CleanupWork.JobBudget);
                using (var scope = serviceScopeFactory.CreateScope())
                {
                    CMSDatabase db = scope.ServiceProvider.GetRequiredService<CMSDatabase>();
                    var logger = scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("StoreCMS.Cleanup");
                    using var jobScope = logger?.BeginScope(run);
                    Exception archiveFailure = null;
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        TransferLogsFromDbToFiles(db, scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(), jobBudget.Token);
                        ReportPhase(logger, Operation.ArchiveAudit, start, null);
                    }
                    catch (Exception error)
                    {
                        archiveFailure = error;
                        ReportPhase(logger, Operation.ArchiveAudit, start, error);
                        phaseReported = true;
                    }
                    start = Stopwatch.GetTimestamp();
                    try
                    {
                        ClearVisitorList(db, jobBudget.Token);
                        ReportPhase(logger, Operation.DeleteVisitors, start, null);
                    }
                    catch (Exception error)
                    {
                        ReportPhase(logger, Operation.DeleteVisitors, start, error);
                        phaseReported = true;
                        if (archiveFailure != null) throw new AggregateException(archiveFailure, error);
                        throw;
                    }
                    if (archiveFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(archiveFailure).Throw();
                }
            }
            catch (Exception error)
            {
                if (phaseReported) Interlocked.Exchange(ref lastFailure, error);
                else ReportFailure(error, Operation.ArchiveAudit, run);
            }
            finally
            {
                // [Комментарий ИИ-агента]: Scope и аварийная диагностика завершаются до сигнала об окончании работы.
                lock (lifecycleLock)
                {
                    activeWork = null;
                    work.SetResult();
                }
            }
        }

        private void ReportPhase(ILogger logger, Operation operation, long start, Exception error)
        {
            bool cancelled = error is OperationCanceledException && cleanupCancellation.IsCancellationRequested;
            var code = cancelled ? TechnicalCode.CleanupPhaseCancelled : error == null
                ? TechnicalCode.CleanupPhaseCompleted : TechnicalCode.CleanupPhaseFailed;
            var stage = error is OperationCanceledException && !cancelled ? FailureStage.Deadline : FailureStage.Unspecified;
            var data = TechnicalLog.WithFailureContext(new TechnicalEvent(code, operation, stage,
                DurationMs: TechnicalLog.Elapsed(start)), error);
            logger.Record(error == null || cancelled ? LogLevel.Information : LogLevel.Error, data, error);
        }

        private void ReportFailure(Exception error, Operation operation, JobLogScope? job = null)
        {
            Interlocked.Exchange(ref lastFailure, error);
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("StoreCMS.Cleanup");
                using var jobScope = job.HasValue ? logger.BeginScope(job.Value) : null;
                var code = operation == Operation.StopCleanup ? TechnicalCode.CleanupStopFailed : TechnicalCode.CleanupPhaseFailed;
                logger.Record(LogLevel.Error, TechnicalLog.WithFailureContext(new TechnicalEvent(code, operation), error), error);
            }
            catch (Exception loggingError)
            {
                Exception failure = new AggregateException(error, loggingError);
                Interlocked.Exchange(ref lastFailure, failure);
                try
                {
                    Console.Error.WriteLine(TechnicalJson.Create("StoreCMS.Cleanup", LogLevel.Error, default,
                        new TechnicalEvent(TechnicalCode.NormalizationFailed, operation), failure, Guid.Empty, job: job?.Id));
                }
                catch (Exception fallbackError)
                {
                    Interlocked.Exchange(ref lastFailure, new AggregateException(failure, fallbackError));
                }
            }
        }
    }
}
