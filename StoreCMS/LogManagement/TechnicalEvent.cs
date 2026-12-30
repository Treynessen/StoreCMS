using System;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Treynessen.LogManagement;

internal enum TechnicalCode
{
    Starting = 1001, InstallationPreserved = 1002, InstallationCompleted = 1003,
    StartupFailed = 1004, Ready = 1005, Stopped = 1006, ConfigurationFallback = 1010, FeedPathConflict = 1011,
    RequestFailed = 1301, SlowRequest = 1302, UnexpectedStatus = 1303,
    FileChannelFailure = 1501, QueueOverflow = 1502, FileChannelReopened = 1503,
    StorageCheckpoint = 1504, NormalizationFailed = 1505,
    AdminOperationFailed = 2201, CommittedAuditFailure = 2202, AdminConflict = 2203,
    AuditArchiveInvalid = 2204, SlowDatabaseCommand = 2401, VisitorStatisticsFailed = 2501,
    TemplateRenderFailed = 4101, ChunkRenderFailed = 4102, ProductBlockRenderFailed = 4103, FeedGenerationFailed = 4104, FeedCacheCleanupFailed = 4105,
    ImageRejected = 4301, ImageFailed = 4302, ImageRevisionInvalid = 4303,
    FileOperationFailed = 4401, CleanupPhaseFailed = 5101, CleanupPhaseCompleted = 5102,
    CleanupStopFailed = 5103, CleanupPhaseCancelled = 5104,
    DatabaseBackupCompleted = 5301, DatabaseBackupFailed = 5302, DatabaseBackupCancelled = 5303
}

internal enum Operation
{
    Unspecified, BuildHost, ReadConfiguration, ValidateConnection, RazorImports, Install, ValidateInstallation,
    Bootstrap, StartHost, StopHost, Request, PublicPage, Admin, Search, Statistics, CreateUser,
    ChangeInitialPassword, EditProfile, AddSynonym, AuditAfterCommit, ReadAudit, ExecuteCommand,
    RenderTemplate, RenderChunk, RenderProductBlock, UploadImage, GenerateImage, ReadImageRevision,
    UploadFile, WriteView, PublishProductBlock, EditProduct, DeleteProduct, DeletePage,
    RenameImage, ArchiveAudit, DeleteVisitors, StopCleanup, WriteJournal, DatabaseBackup
}

internal enum CommitOutcome { Unspecified, NotAttempted, RolledBack, Committed, Unknown }
internal enum FailureStage
{
    Unspecified, Open, Read, Validate, Decode, Encode, Publish, StageFiles, DatabaseWrite,
    Commit, Rollback, Compensate, Cleanup, ConfigureCulture, ConfigureAccess, ConfigureSettings,
    HostStop, Deadline, ExecuteView, MissingOriginal, ConfigureSearch, ConfigureNotFound, ConfigureGarbageCollection
}
internal enum StartupReason
{
    Unspecified, ConfigurationUnavailable, PostgreSqlProviderRequired, ConnectionStringRequired, ExplicitTargetRequired,
    InvalidConnectionConfiguration, RazorViewImportsInitializationFailed, InstallationBusy, InitialAdminPasswordRequiredOrInvalid,
    CreatedbPermissionRequired, CreateDatabaseOutcomeUnconfirmed, SchemaOutcomeUnconfirmed, UnknownOrDamagedDatabase,
    ValidationUnavailable, BootstrapOutcomeUnconfirmed, InstallationUnavailable, CommitNotAcknowledged, ConcurrentOperation,
    PermissionDenied, BeforeCommitFailure, InstallationRequiresReview, SchemaNotAccepted, InspectionUnavailable,
    ExplicitPermissionRequired, AdvisoryPermissionMissing, AdvisoryLockBusy, PostInsertInvariantFailed, TargetMismatch,
    WriteTransactionRequired, AdminPanelPathInvalid, AdminPanelPathConflict,
    PublicTemplateSnapshotUnavailable, PublicTemplateConditionsCommitUnconfirmed, FeedsUpgradeOutcomeUnconfirmed, FeedStorageUnavailable
}

internal sealed record TechnicalEvent(TechnicalCode Code, Operation Operation,
    FailureStage Stage = FailureStage.Unspecified, CommitOutcome CommitOutcome = CommitOutcome.Unspecified,
    long? DurationMs = null, int? ObjectId = null, int? StatusCode = null, bool? ResponseStarted = null,
    long? Count = null, bool CoversResponse = false, StartupReason Reason = StartupReason.Unspecified,
    long? Suppressed = null);

internal sealed class RequestLogScope
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal Operation Operation { get; set; }
    internal bool FailureRecorded { get; set; }
    internal int PartialFailures { get; set; }
}

internal readonly record struct JobLogScope(Guid Id);

internal static class TechnicalLog
{
    private const string FailureContext = "StoreCMS.TechnicalFailure";
    private sealed record FailureContextFields(Operation Operation, FailureStage Stage, CommitOutcome Outcome);

    internal static ILogger For(HttpContext context, string category) =>
        context?.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(category);

    internal static void Record(this ILogger logger, LogLevel level, TechnicalEvent data, Exception error = null)
    {
        if (logger?.IsEnabled(level) != true) return;
        logger.Log(level, new EventId((int)data.Code, data.Code.ToString()), data, error, static (state, _) => state.Code.ToString());
    }

    internal static long Elapsed(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    internal static bool IsDatabaseConflict(Exception error)
    {
        for (int i = 0; i < 8 && error != null; i++, error = error.InnerException)
            if (error is PostgresException { SqlState: "23505" or "40P01" or "40001" }) return true;
        return false;
    }

    internal static void RecordAdminFailure(HttpContext context, Operation operation, Exception error,
        CommitOutcome outcome = CommitOutcome.Unspecified, int? status = null)
    {
        if (error is OperationCanceledException && context?.RequestAborted.IsCancellationRequested == true) return;
        bool conflict = IsDatabaseConflict(error);
        For(context, "StoreCMS.Admin").Record(conflict ? LogLevel.Information : LogLevel.Error,
            new TechnicalEvent(conflict ? TechnicalCode.AdminConflict : TechnicalCode.AdminOperationFailed,
                operation, FailureStage.DatabaseWrite, outcome, StatusCode: status, CoversResponse: true), error);
    }

    internal static void Mark(Exception error, Operation operation, FailureStage stage, CommitOutcome outcome = CommitOutcome.Unspecified)
    {
        try { error.Data[FailureContext] = new FailureContextFields(operation, stage, outcome); }
        catch (NotSupportedException) { }
        catch (InvalidOperationException) { }
    }

    internal static TechnicalEvent WithFailureContext(TechnicalEvent data, Exception error)
    {
        for (int i = 0; i < 8 && error != null; i++, error = error.InnerException)
            if (error.Data[FailureContext] is FailureContextFields fields)
                return data with { Operation = fields.Operation, Stage = fields.Stage, CommitOutcome = fields.Outcome };
        return data;
    }
}
