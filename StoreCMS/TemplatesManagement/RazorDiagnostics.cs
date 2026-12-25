using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Treynessen.LogManagement;

namespace Treynessen.TemplatesManagement;

public static class RazorDiagnostics
{
    public static bool IsRequestCancellation(HttpContext context, Exception error) =>
        error is OperationCanceledException && context.RequestAborted.IsCancellationRequested;

    public static void ChunkFailed(HttpContext context, Exception error, int? chunkId = null) =>
        Record(context, TechnicalCode.ChunkRenderFailed, Operation.RenderChunk, error, chunkId);

    public static void ProductBlockFailed(HttpContext context, Exception error, int? productId = null) =>
        Record(context, TechnicalCode.ProductBlockRenderFailed, Operation.RenderProductBlock, error, productId);

    public static void PageTemplateSettingInvalid(HttpContext context, bool search, FormatException error) =>
        TechnicalLog.For(context, "StoreCMS.Admin").Record(LogLevel.Warning,
            new TechnicalEvent(TechnicalCode.ConfigurationFallback, Operation.ReadConfiguration,
                search ? FailureStage.ConfigureSearch : FailureStage.ConfigureNotFound), error);

    private static void Record(HttpContext context, TechnicalCode code, Operation operation, Exception error, int? id)
    {
        if (IsRequestCancellation(context, error)) return;
        var request = context.Features.Get<RequestLogScope>();
        if (request != null && request.PartialFailures++ >= 3) return;
        TechnicalLog.For(context, "StoreCMS.Razor").Record(LogLevel.Error,
            new TechnicalEvent(code, operation, ObjectId: id), error);
    }
}
