using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Treynessen.SettingsManagement;

namespace Treynessen.LogManagement;

internal sealed class TechnicalHttp(RequestDelegate next, ILoggerFactory loggerFactory, IWebHostEnvironment environment,
    AdminPanelAddress adminAddress)
{
    private readonly ILogger logger = loggerFactory.CreateLogger("StoreCMS.Http");
    private const int SlowRequestMs = 1000;

    public async Task InvokeAsync(HttpContext context)
    {
        var scope = new RequestLogScope
        {
            Operation = adminAddress.Matches(context.Request.Path) ? Operation.Admin
                : context.Request.Path.Equals("/search", StringComparison.OrdinalIgnoreCase) ? Operation.Search : Operation.PublicPage
        };
        context.Features.Set(scope);
        using var request = logger.BeginScope(scope);
        string id = scope.Id.ToString("N");
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Request-ID"] = id;
            return Task.CompletedTask;
        });
        long start = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
            return;
        }
        catch (Exception error)
        {
            bool started = context.Response.HasStarted;
            var data = TechnicalLog.WithFailureContext(new TechnicalEvent(TechnicalCode.RequestFailed, scope.Operation,
                DurationMs: TechnicalLog.Elapsed(start), StatusCode: started ? context.Response.StatusCode : 500,
                ResponseStarted: started, CoversResponse: true), error);
            if (data.Operation == Operation.RenderTemplate)
                data = data with { Code = TechnicalCode.TemplateRenderFailed };
            else if (data.Operation is Operation.UploadImage or Operation.GenerateImage)
                data = data with { Code = TechnicalCode.ImageFailed };
            else if (data.Operation is Operation.UploadFile or Operation.WriteView or Operation.PublishProductBlock or Operation.RenameImage ||
                error is System.IO.IOException or UnauthorizedAccessException)
                data = data with { Code = TechnicalCode.FileOperationFailed };
            logger.Record(LogLevel.Error, data, error);
            if (environment.IsDevelopment()) throw;
            if (started) context.Abort();
            else
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
            return;
        }
        if (context.RequestAborted.IsCancellationRequested) return;
        long elapsed = TechnicalLog.Elapsed(start);
        int status = context.Response.StatusCode;
        if (status >= 500 && !scope.FailureRecorded)
            logger.Record(LogLevel.Error, new TechnicalEvent(TechnicalCode.UnexpectedStatus, scope.Operation,
                DurationMs: elapsed, StatusCode: status));
        else if (status < 400 && elapsed >= SlowRequestMs && context.Features.Get<StaticResponse>() == null)
            logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.SlowRequest, scope.Operation,
                DurationMs: elapsed, StatusCode: status));
    }

    internal sealed class StaticResponse
    {
        internal static readonly StaticResponse Instance = new();
    }
}
