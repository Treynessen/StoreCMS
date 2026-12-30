using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Hosting;

internal sealed class DatabaseMaintenance
{
    private readonly object sync = new();
    private int workers;
    private bool closed;
    private bool unresolved;
    private TaskCompletionSource drained;
    private WorkLease excluded;

    internal WorkLease TryEnter()
    {
        lock (sync)
        {
            if (closed) return null;
            workers++;
            return new WorkLease(this);
        }
    }

    internal Task TryClose(WorkLease initiator = null)
    {
        lock (sync)
        {
            if (closed || (initiator != null && (initiator.Owner != this || !initiator.Active))) return null;
            closed = true;
            excluded = initiator;
            drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SignalDrain();
            return drained.Task;
        }
    }

    internal void Reopen()
    {
        lock (sync)
        {
            excluded = null;
            drained = null;
            closed = false;
            unresolved = false;
        }
    }

    internal void MarkUnresolved()
    {
        lock (sync) unresolved = true;
    }

    internal bool IsUnresolved
    {
        get { lock (sync) return unresolved; }
    }

    private void SignalDrain()
    {
        if (closed && workers == (excluded?.Active == true ? 1 : 0)) drained.TrySetResult();
    }

    internal sealed class WorkLease(DatabaseMaintenance owner) : IDisposable
    {
        internal DatabaseMaintenance Owner { get; } = owner;
        internal bool Active { get; private set; } = true;

        public void Dispose()
        {
            lock (Owner.sync)
            {
                if (!Active) return;
                Active = false;
                Owner.workers--;
                Owner.SignalDrain();
            }
        }
    }
}

internal sealed class DatabaseMaintenanceMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, DatabaseMaintenance maintenance, PublicTemplateCatalog templates)
    {
        using var admission = maintenance.TryEnter();
        if (admission == null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            if (maintenance.IsUnresolved)
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Результат операции с базой данных не установлен. Обслуживание закрыто до проверки администратором сервера.");
            }
            return;
        }

        context.Features.Set(admission);
        context.Features.Set(templates.Current);
        try { await next(context); }
        finally
        {
            context.Features.Set<PublicTemplateSnapshot>(null);
            context.Features.Set<DatabaseMaintenance.WorkLease>(null);
        }
    }
}
