using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Context;
using Treynessen.Hosting;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.Security;
using Treynessen.SettingsManagement;

namespace Treynessen.Database.Backup;

internal sealed class DatabaseBackupHttp(RequestDelegate next, AdminPanelAddress adminAddress)
{
    internal const string Suffix = "/_database-backup";
    internal const long UploadLimit = DatabaseBackupExporter.MaxFileBytes + 64 * 1024;
    private const int ControlLimit = 8 * 1024;
    private readonly PathString path = new("/" + adminAddress.RelativePath + Suffix);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(context.Request.Method) || !context.Request.IsHttps)
        {
            await Reply(context, 404, "Операция недоступна.");
            return;
        }
        string operation = context.Request.Query["operation"].ToString();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } max)
            max.MaxRequestBodySize = operation switch
            {
                "validate" => UploadLimit,
                "restore" => 6 * DatabaseRestoreService.LegacyProductBlockLimit + ControlLimit,
                _ => ControlLimit
            };

        var services = context.RequestServices;
        var db = services.GetRequiredService<CMSDatabase>();
        var user = SecurityFunctions.CheckCookies(db, context);
        if (user == null || !SessionToken.TryHash(context.Request.Cookies[SessionCookies.Name], out string session))
        {
            await Reply(context, 401, "Войдите в административную панель повторно.");
            return;
        }
        context.Items["AccessLevelConfiguration"] = services.GetRequiredService<AccessLevelConfiguration>();
        if (!SecurityFunctions.HasAccessTo(AdminPanelPages.RestoreDatabaseBackup, user, context) ||
            !DatabaseBackupAccess.IsSystemUser(db, user))
        {
            await Reply(context, 403, "Операция доступна только системному пользователю.");
            return;
        }

        try
        {
            if (operation != "download" && !context.Request.Headers.ContainsKey(AdminAntiforgery.HeaderName))
            {
                await Reply(context, 400, "Проверка запроса не пройдена. Обновите страницу.");
                return;
            }
            await services.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var slot = services.GetRequiredService<BackupUploadSlot>();
            var restore = services.GetRequiredService<DatabaseRestoreService>();

            switch (operation)
            {
                case "validate":
                    await Validate(context, services.GetRequiredService<DatabaseBackupValidator>(), slot, db, user.ID, session);
                    return;
                case "cancel":
                    if (TryId(context, out var cancelled)) slot.Cancel(cancelled, user.ID, session);
                    context.Response.StatusCode = 204;
                    return;
                case "restore":
                    await Restore(context, restore, slot, user.ID, session, services.GetRequiredService<EngineRestart>());
                    return;
                case "list":
                    await context.Response.WriteAsJsonAsync(restore.ListSafety());
                    return;
                case "delete":
                    if (!TryId(context, out var deleted)) { await Reply(context, 400, "Копия не выбрана."); return; }
                    if (!DatabaseBackupAccess.IsSystemUser(db, user) ||
                        !SessionStore.IsCurrent(db, context, user, AdminSessionPolicy.Instance, DateTime.UtcNow))
                    {
                        await Reply(context, 403, "Полномочия системного пользователя изменились.");
                        return;
                    }
                    var deletion = restore.DeleteSafety(deleted);
                    if (deletion == SafetyDeletion.Deleted) context.Response.StatusCode = 204;
                    else await Reply(context, deletion == SafetyDeletion.Protected ? 409 : 404,
                        deletion == SafetyDeletion.Protected ? "Эта страховочная копия защищена." : "Страховочная копия отсутствует.");
                    return;
                case "download":
                    var form = await context.Request.ReadFormAsync(context.RequestAborted);
                    if (!Guid.TryParseExact(form["id"].ToString(), "N", out var id) || id == Guid.Empty)
                    { await Reply(context, 400, "Копия не выбрана."); return; }
                    await using (var file = restore.OpenSafety(id))
                    {
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength = file.Length;
                        context.Response.Headers.ContentDisposition = $"attachment; filename=\"storecms-safety-{id:N}.json\"";
                        await file.CopyToAsync(context.Response.Body, context.RequestAborted);
                    }
                    return;
                default:
                    await Reply(context, 404, "Операция отсутствует.");
                    return;
            }
        }
        catch (BadHttpRequestException error) when (!context.Response.HasStarted)
        {
            int status = error.StatusCode == 413 ? 413 : 400;
            await Reply(context, status, status == 413 ? "Файл превышает лимит 128 МиБ." : "Некорректный запрос.");
        }
        catch (Exception error) when (!context.Response.HasStarted &&
            error is AntiforgeryValidationException or InvalidDataException or JsonException)
        {
            await Reply(context, 400, "Проверка запроса не пройдена. Обновите страницу или выберите файл заново.");
        }
        catch (Exception error) when (!context.Response.HasStarted && error is FileNotFoundException or DirectoryNotFoundException)
        {
            await Reply(context, 404, "Страховочная копия отсутствует.");
        }
        catch (Exception error) when (!context.Response.HasStarted && error is IOException or UnauthorizedAccessException)
        {
            await Reply(context, 503, "Приватное хранилище временно недоступно.");
        }
    }

    private static async Task Validate(HttpContext context, DatabaseBackupValidator validator, BackupUploadSlot slot,
        CMSDatabase db, int user, string session)
    {
        var request = context.Request;
        if (request.ContentLength > UploadLimit)
        {
            await Reply(context, 413, "Файл превышает лимит 128 МиБ.");
            return;
        }
        if (!TryId(context, out var id) || !MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            await Reply(context, 400, "Выберите один JSON-файл.");
            return;
        }
        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 128)
        {
            await Reply(context, 400, "Некорректная загрузка файла.");
            return;
        }
        var attempt = slot.Begin(id, user, session);
        if (attempt == null)
        {
            await Reply(context, 409, "Уже проверяется или ожидает восстановления другая копия.");
            return;
        }

        BackupValidationResult result = null;
        bool published = false;
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, attempt.Cancellation.Token);
            cancel.CancelAfter(TimeSpan.FromMinutes(2));
            var token = cancel.Token;
            var multipart = new MultipartReader(boundary, request.Body) { HeadersCountLimit = 8, HeadersLengthLimit = 4096 };
            var section = await multipart.ReadNextSectionAsync(token);
            if (section == null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase) ||
                HeaderUtilities.RemoveQuotes(disposition.Name).Value != "backup" ||
                (!disposition.FileName.HasValue && !disposition.FileNameStar.HasValue))
            {
                await Reply(context, 400, "Выберите один JSON-файл.");
                return;
            }
            var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
            name = Path.GetFileName((name ?? "").Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(name) || name.Length > 240)
            {
                await Reply(context, 400, "Имя файла пустое или слишком длинное.");
                return;
            }
            result = await validator.ValidateAsync(section.Body, token);
            if (!result.Success)
            {
                var error = result.Error;
                int status = error.Code switch
                {
                    BackupValidationIssue.Size when result.FileBytes != 0 => 413,
                    BackupValidationIssue.Busy => 409,
                    BackupValidationIssue.Deadline => 504,
                    BackupValidationIssue.Files => 503,
                    _ => 422
                };
                await Reply(context, status, error.Message);
                return;
            }
            if (await multipart.ReadNextSectionAsync(token) != null)
            {
                await Reply(context, 400, "Допускается только один файл.");
                return;
            }
            token.ThrowIfCancellationRequested();
            var markers = await db.SecurityInstallation.AsNoTracking().Take(2).ToArrayAsync(token);
            if (markers.Length != 1 || markers[0].SystemUserId != user)
            {
                await Reply(context, 403, "Полномочия системного пользователя изменились.");
                return;
            }
            var current = markers[0];
            var response = new
            {
                id = id.ToString("N"), name, bytes = result.FileBytes, createdUtc = result.CreatedUtc,
                version = result.FormatVersion, profile = result.Profile, rows = result.RowCount,
                integrity = "SHA-256 совпадает", missingVisitedPages = result.MissingVisitedPages,
                clearsFeeds = !result.File.Layout.HasFeeds,
                crossInstallation = !result.File.Layout.Installation.Matches(
                    current.InitializedUtc, current.SystemUserId, current.SystemUserTypeId),
                minutes = BackupUploadSlot.Retention.TotalMinutes
            };
            published = slot.Publish(attempt, result);
            if (!published) return;
            await context.Response.WriteAsJsonAsync(response, cancellationToken: token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            if (published) slot.Cancel(id, user, session);
            await Reply(context, 408, "Проверка отменена или истекло время загрузки.");
        }
        catch (OperationCanceledException)
        {
            if (published) slot.Cancel(id, user, session);
            throw;
        }
        finally
        {
            if (!published) result?.Dispose();
            slot.End(attempt);
        }
    }

    private sealed class RestoreInput
    {
        public string Password { get; init; }
        public string LegacyProductBlock { get; init; }
        public bool Confirmed { get; init; }
        public bool CrossInstallationConfirmed { get; init; }
    }

    private static async Task Restore(HttpContext context, DatabaseRestoreService restore, BackupUploadSlot slot,
        int user, string session, EngineRestart restart)
    {
        if (!restart.CanRequest)
        {
            await Reply(context, 409, "Управляемый перезапуск сейчас недоступен.");
            return;
        }
        if (!TryId(context, out var id))
        {
            await Reply(context, 400, "Сначала проверьте резервную копию.");
            return;
        }
        var input = context.Request.HasJsonContentType()
            ? await context.Request.ReadFromJsonAsync<RestoreInput>(context.RequestAborted) : null;
        if (input?.Confirmed != true || string.IsNullOrEmpty(input.Password) || input.Password.Length > 1024)
        {
            await Reply(context, 400, "Подтвердите восстановление и введите пароль из копии.");
            return;
        }
        using var entry = slot.Take(id, user, session);
        if (entry == null)
        {
            await Reply(context, 409, "Срок проверки истёк или копия уже использована. Проверьте файл заново.");
            return;
        }

        var result = await restore.RestoreAsync(entry.File, user, input.Password,
            stop => EngineRestart.AfterResponseOrDisconnect(context, stop),
            context.Features.Get<DatabaseMaintenance.WorkLease>(), context.RequestAborted, session,
            input.CrossInstallationConfirmed, input.LegacyProductBlock);
        if (result.Status == DatabaseRestoreStatus.Restored)
        {
            LogSuccessfulRestore(context);
            if (context.RequestAborted.IsCancellationRequested) return;
            context.Response.StatusCode = 202;
            await context.Response.WriteAsJsonAsync(new { message = "Данные восстановлены. Ожидается перезапуск движка." });
            return;
        }
        if (context.RequestAborted.IsCancellationRequested) return;
        var (status, message) = result.Status switch
        {
            DatabaseRestoreStatus.Forbidden => (403, "Пароль из копии неверен или полномочия системного пользователя изменились."),
            DatabaseRestoreStatus.ConfirmationRequired => (409, "Проверьте файл заново и подтвердите восстановление копии другой установки."),
            DatabaseRestoreStatus.ProductBlockRequired => (422, "Для копии JSON v1 выберите подлинный непустой product_block.template размером до 4 МиБ."),
            DatabaseRestoreStatus.InvalidPublicTemplates => (422, "В копии или товарном блоке обнаружены ошибки языка StoreCMS либо циклическая зависимость. Восстановление отменено."),
            DatabaseRestoreStatus.Incompatible => (422, "Копия несовместима с текущей установкой или профилем базы."),
            DatabaseRestoreStatus.SafetyUnavailable => (507, "Не удалось создать страховочную копию. Проверьте хранилище. Если сохранено восемь копий, скачайте и удалите ненужные."),
            DatabaseRestoreStatus.Indeterminate => (503, "Результат фиксации не установлен. Сайт остаётся в режиме обслуживания. Страховочная копия и служебная запись сохранены, если они были созданы."),
            DatabaseRestoreStatus.Busy or DatabaseRestoreStatus.LockConflict => (409, "Восстановление не началось: выполняется другая операция или база занята."),
            DatabaseRestoreStatus.Cancelled => (408, "Операция отменена до подтверждённой фиксации."),
            DatabaseRestoreStatus.RestartUnavailable => (503, "Перезапуск недоступен. Если операция уже завершилась, проверьте состояние движка."),
            _ => (422, "Восстановление не выполнено. Изменения транзакции отменены.")
        };
        await Reply(context, status, message, result.SafetyId);
    }

    private static void LogSuccessfulRestore(HttpContext context)
    {
        using var scope = context.RequestServices.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CMSDatabase>();
        db.Database.SetCommandTimeout(2);
        try
        {
            // [Комментарий ИИ-агента]: При восстановлении другой установки ID системного пользователя может измениться.
            int? id = db.SecurityInstallation.Where(row => row.ID == 0).Select(row => row.SystemUserId).SingleOrDefault();
            if (id.HasValue && db.Users.Find(id.Value) is { } owner)
            {
                var localization = scope.ServiceProvider.GetRequiredService<IAdminPanelLogLocalization>();
                LogManagementFunctions.TryAddCommittedAdminPanelLog(db, context, localization.DatabaseRestored, owner);
            }
        }
        catch (System.Data.Common.DbException error)
        {
            TechnicalLog.For(context, "StoreCMS.SecurityAudit").Record(Microsoft.Extensions.Logging.LogLevel.Error,
                new TechnicalEvent(TechnicalCode.CommittedAuditFailure, Operation.AuditAfterCommit,
                    FailureStage.DatabaseWrite, CommitOutcome.Committed), error);
        }
    }

    private static bool TryId(HttpContext context, out Guid id) =>
        Guid.TryParseExact(context.Request.Query["id"].ToString(), "N", out id) && id != Guid.Empty;

    private static Task Reply(HttpContext context, int status, string message, Guid? safety = null)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { message, safetyId = safety?.ToString("N") });
    }
}
