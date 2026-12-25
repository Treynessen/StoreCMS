using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Treynessen.LogManagement;

internal static class TechnicalJson
{
    internal const int MaximumLineBytes = 16 * 1024;
    private static readonly string EngineVersion =
        typeof(TechnicalJson).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "14A";

    internal static string Create(string category, LogLevel level, EventId eventId, TechnicalEvent data,
        Exception error, Guid startup, RequestLogScope request = null, Guid? job = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1,
            ["timestampUtc"] = DateTime.UtcNow,
            ["level"] = level.ToString(),
            ["category"] = Category(category),
            ["eventId"] = data == null ? eventId.Id : (int)data.Code,
            ["eventName"] = data?.Code.ToString() ?? "FrameworkEvent",
            ["message"] = data?.Code.ToString() ?? "FrameworkEvent",
            ["engineVersion"] = EngineVersion,
            ["startupId"] = startup.ToString("N")
        };
        if (request != null)
        {
            fields["requestId"] = request.Id.ToString("N");
            if (request.Operation != Operation.Unspecified) fields["routeClass"] = request.Operation.ToString();
        }
        if (job.HasValue) fields["jobRunId"] = job.Value.ToString("N");
        if (data != null)
        {
            if (data.Operation != Operation.Unspecified) fields["operation"] = data.Operation.ToString();
            if (data.Stage != FailureStage.Unspecified) fields["phase"] = data.Stage.ToString();
            if (data.CommitOutcome != CommitOutcome.Unspecified) fields["commitOutcome"] = data.CommitOutcome.ToString();
            if (data.DurationMs.HasValue) fields["durationMs"] = data.DurationMs.Value;
            if (data.ObjectId.HasValue) fields["objectId"] = data.ObjectId.Value;
            if (data.StatusCode.HasValue) fields["statusCode"] = data.StatusCode.Value;
            if (data.ResponseStarted.HasValue) fields["responseStarted"] = data.ResponseStarted.Value;
            if (data.Count.HasValue) fields["count"] = data.Count.Value;
            if (data.Reason != StartupReason.Unspecified) fields["reason"] = data.Reason.ToString();
            if (data.Suppressed.HasValue) fields["suppressedInPreviousWindow"] = data.Suppressed.Value;
        }
        if (error != null)
        {
            int frames = 100, branches = 10;
            fields["exception"] = Describe(error, ref frames, ref branches, 0);
        }
        string line = JsonSerializer.Serialize(fields);
        if (Encoding.UTF8.GetByteCount(line) + 2 <= MaximumLineBytes) return line;
        int limitedFrames = 20, limitedBranches = 5;
        fields["exception"] = Describe(error, ref limitedFrames, ref limitedBranches, 0);
        fields["stackTruncated"] = true;
        return JsonSerializer.Serialize(fields);
    }

    private static Dictionary<string, object> Describe(Exception error, ref int frames, ref int branches, int depth)
    {
        var result = new Dictionary<string, object> { ["type"] = TypeName(error.GetType()) };
        if (error is PostgresException pg && IsSqlState(pg.SqlState))
            result["sqlState"] = pg.SqlState;
        if (error is System.Net.Sockets.SocketException socket)
            result["socketError"] = socket.SocketErrorCode.ToString();
        if (error is ICompilationException compilation)
        {
            var diagnostics = new List<object>();
            foreach (var failure in compilation.CompilationFailures)
            {
                foreach (var diagnostic in failure.Messages)
                {
                    if (diagnostics.Count == 4) break;
                    diagnostics.Add(new { line = diagnostic.StartLine, column = diagnostic.StartColumn });
                }
                if (diagnostics.Count == 4) break;
            }
            if (diagnostics.Count > 0) result["razorDiagnostics"] = diagnostics;
        }
        var trace = new StackTrace(error, true);
        var stack = new List<Dictionary<string, object>>(Math.Min(frames, trace.FrameCount));
        for (int i = 0; i < trace.FrameCount && frames > 0; i++, frames--)
        {
            StackFrame frame = trace.GetFrame(i);
            MethodBase method = frame?.GetMethod();
            var item = new Dictionary<string, object>
            {
                ["method"] = method?.DeclaringType is Type type && IsKnownAssembly(type)
                    ? Bounded(TypeName(type) + "." + method.Name, 155)
                    : "DynamicOrExternal." + (method?.Name == "ExecuteAsync" ? "ExecuteAsync" : "Frame")
            };
            if (frame?.GetFileLineNumber() is int line && line > 0) item["line"] = line;
            stack.Add(item);
        }
        result["stack"] = stack;
        var inner = new List<Dictionary<string, object>>();
        IReadOnlyList<Exception> causes = error is AggregateException aggregate
            ? aggregate.InnerExceptions : error.InnerException == null ? Array.Empty<Exception>() : new[] { error.InnerException };
        foreach (Exception cause in causes)
        {
            if (branches <= 0 || depth >= 7) break;
            branches--;
            inner.Add(Describe(cause, ref frames, ref branches, depth + 1));
        }
        if (inner.Count != 0) result["inner"] = inner;
        bool cleanupTruncated = false;
        if ((error.Data["StoreCMS.Upload.CleanupException"] ?? error.Data["StoreCMS.RazorPublication.CleanupException"]) is Exception cleanup)
        {
            if (branches > 0 && depth < 7)
            {
                branches--;
                result["cleanupException"] = Describe(cleanup, ref frames, ref branches, depth + 1);
            }
            else cleanupTruncated = true;
        }
        if (stack.Count != trace.FrameCount || inner.Count != causes.Count || cleanupTruncated) result["stackTruncated"] = true;
        return result;
    }

    private static bool IsKnownAssembly(Type type)
    {
        string name = type.Assembly.GetName().Name ?? "";
        return name is "StoreCMS" or "Npgsql" or "System.Private.CoreLib" or "SkiaSharp"
            || name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    private static string TypeName(Type type) => IsKnownAssembly(type) ? Bounded(type.Name, 88) : "ExternalException";
    private static string Bounded(string value, int size) => value.Length <= size ? value : value[..size];

    private static string Category(string value)
    {
        if (value is "StoreCMS.Startup" or "StoreCMS.Http" or "StoreCMS.Razor" or "StoreCMS.Admin" or
            "StoreCMS.Images" or "StoreCMS.Database" or "StoreCMS.Statistics" or "StoreCMS.Logging" or
            "StoreCMS.SecurityAudit" or "StoreCMS.Cleanup" or "Microsoft.EntityFrameworkCore.Database.Command"
            or "Microsoft.EntityFrameworkCore.Database.Connection" or "Microsoft.EntityFrameworkCore.Update"
            or "Microsoft.EntityFrameworkCore.Query" or "Microsoft.AspNetCore.Server.Kestrel")
            return value;
        if (value.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal))
            return "Microsoft.EntityFrameworkCore";
        if (value.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal))
            return "Microsoft.AspNetCore";
        if (value.StartsWith("Npgsql", StringComparison.Ordinal))
            return "Npgsql";
        return "StoreCMS.Framework";
    }

    private static bool IsSqlState(string value)
    {
        if (value?.Length != 5) return false;
        foreach (char c in value)
            if (c is not (>= '0' and <= '9') and not (>= 'A' and <= 'Z')) return false;
        return true;
    }
}
