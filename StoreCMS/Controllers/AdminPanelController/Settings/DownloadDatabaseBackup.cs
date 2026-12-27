using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Backup;
using Treynessen.Database.Entities;
using Treynessen.Localization;
using Treynessen.Security;

namespace Treynessen.Controllers;

public partial class AdminPanelController
{
    private bool CanExportDatabaseBackup(User user)
    {
        if (!SecurityFunctions.HasAccessTo(AdminPanelPages.DownloadDatabaseBackup, user, HttpContext))
            return false;

        // [Комментарий ИИ-агента]: Для выдачи файла отсутствие или неоднозначность системной записи означает отказ.
        var markers = db.SecurityInstallation.AsNoTracking().Take(2).ToArray();
        return markers.Length == 1 && markers[0].ID == 0 && markers[0].SchemaVersion == 3 &&
            markers[0].LegacyPasswordResetCompleted && markers[0].SystemUserId == user.ID;
    }

    private async Task<IActionResult> DownloadDatabaseBackupAsync(User user, string requestId)
    {
        if (!CanExportDatabaseBackup(user))
            return StatusCode(StatusCodes.Status403Forbidden);

        var messages = HttpContext.RequestServices.GetRequiredService<ISettingsLocalization>();
        var exporter = HttpContext.RequestServices.GetRequiredService<DatabaseBackupExporter>();
        try
        {
            var backup = await exporter.ExportAsync(HttpContext.RequestAborted, requiredSystemUserId: user.ID);
            Response.RegisterForDispose(backup);
            var timestamp = backup.CreatedUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            SetBackupStatus(requestId, "ready");
            return File(backup.Content, "application/json", $"storecms-db-backup-{timestamp}-UTC.json");
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (DatabaseBackupException error)
        {
            var (status, code, message) = error.Reason switch
            {
                BackupFailure.Forbidden => (StatusCodes.Status403Forbidden, "failed", messages.DatabaseBackupFailed),
                BackupFailure.Busy => (StatusCodes.Status409Conflict, "busy", messages.DatabaseBackupBusy),
                BackupFailure.SizeLimit => (StatusCodes.Status413PayloadTooLarge, "size", messages.DatabaseBackupTooLarge),
                BackupFailure.Deadline => (StatusCodes.Status504GatewayTimeout, "timeout", messages.DatabaseBackupTimeout),
                _ => (StatusCodes.Status503ServiceUnavailable, "failed", messages.DatabaseBackupFailed)
            };
            SetBackupStatus(requestId, code);
            Response.StatusCode = status;
            return Content(message, "text/plain; charset=utf-8");
        }
    }

    private void SetBackupStatus(string requestId, string code)
    {
        if (!Guid.TryParseExact(requestId, "N", out var id))
            return;

        Response.Cookies.Append("StoreCMS.Backup." + id.ToString("N"), code, new CookieOptions
        {
            Path = Request.PathBase.Add(Request.Path).ToUriComponent(),
            Secure = true,
            SameSite = SameSiteMode.Strict,
            MaxAge = TimeSpan.FromMinutes(2)
        });
    }
}
