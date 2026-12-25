using System;
using System.Data.Common;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;

namespace Treynessen.LogManagement
{
    public static partial class LogManagementFunctions
    {
        // [Комментарий ИИ-агента]: Только для события после commit: отказ необязательного журнала не отменяет уже успешную операцию и не требует её повтора.
        public static bool TryAddCommittedAdminPanelLog(CMSDatabase db, HttpContext context, string info, User user = null)
        {
            var previous = db.ChangeTracker.Entries<AdminPanelLog>().Select(e => e.Entity).ToArray();
            try
            {
                AddAdminPanelLog(db, context, info, user);
                return true;
            }
            catch (Exception error) when (error is DbUpdateException || error is DbException)
            {
                foreach (var entry in db.ChangeTracker.Entries<AdminPanelLog>().ToArray())
                    if (entry.State == EntityState.Added && !previous.Contains(entry.Entity)) entry.State = EntityState.Detached;
                // [Комментарий ИИ-агента]: В техническое событие попадает только нормализованная причина; отказ журнала сохраняет результат COMMIT.
                try
                {
                    TechnicalLog.For(context, "StoreCMS.SecurityAudit").Record(LogLevel.Error,
                        new TechnicalEvent(TechnicalCode.CommittedAuditFailure, Operation.AuditAfterCommit,
                            FailureStage.DatabaseWrite, CommitOutcome.Committed), error);
                }
                catch (Exception) { }
                return false;
            }
        }
    }
}
