using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Entities;
using Treynessen.Functions;
using Treynessen.Feeds;
using Treynessen.LogManagement;
using Treynessen.Security;

namespace Treynessen.Controllers;

public partial class AdminPanelController
{
    private IActionResult Feeds()
    {
        HttpContext.Items["pageID"] = AdminPanelPages.Feeds;
        return View("Feeds/Index", db.Feeds.AsNoTracking().OrderBy(row => row.ID).ToArray());
    }

    private IActionResult EditFeed(int? id)
    {
        var row = db.Feeds.AsNoTracking().FirstOrDefault(item => item.ID == id);
        return row == null ? NotFound() : FeedEditor(new FeedModel
        {
            ID = row.ID, Name = row.Name, Extension = row.Extension, TemplateSource = row.TemplateSource
        }, editing: true, address: FeedLocation(row));
    }

    private string FeedLocation(Feed feed) =>
        Request.PathBase.ToUriComponent() + FeedNames.PublicPath(feed.Name, feed.Extension);

    private IActionResult FeedEditor(FeedModel model, bool editing = false, int statusCode = 200, string error = null,
        string address = null)
    {
        HttpContext.Items["pageID"] = AdminPanelPages.Feeds;
        ViewData["Editing"] = editing;
        ViewData["FeedError"] = error;
        ViewData["FeedAddress"] = address;
        var editor = View("Feeds/Edit", model);
        editor.StatusCode = statusCode;
        return editor;
    }

    private IActionResult SaveFeed(int? id, FeedModel model)
    {
        model ??= new FeedModel();
        model.ID = id.GetValueOrDefault();
        var row = id.HasValue ? db.Feeds.Find(id.Value) : new Feed();
        if (row == null) return NotFound();
        bool ajax = string.Equals(Request.Headers["X-Requested-With"].ToString(), "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
        string address = id.HasValue ? FeedLocation(row) : null;
        IActionResult Reject(int status, string message) => ajax
            ? StatusCode(status, new { error = "public_template_edit", message })
            : FeedEditor(model, id.HasValue, status, message, address);

        string name = OtherFunctions.GetCorrectName(model.Name, HttpContext);
        string extension = FeedNames.NormalizeExtension(model.Extension);
        if (!FeedNames.IsFileName(name, extension) || model.TemplateSource?.Contains('\0') == true)
            return Reject(422, "Проверьте имя, расширение и текст шаблона. Имя файла не должно заканчиваться точкой или пробелом.");

        row.Name = name;
        row.Extension = extension;
        row.TemplateSource = model.TemplateSource ?? string.Empty;
        if (!id.HasValue) db.Feeds.Add(row);

        try { db.SaveChanges(); }
        catch (DbUpdateConcurrencyException) { return NotFound(); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Feeds_Name_Extension"
        })
        {
            return Reject(409, "Фид с таким именем и расширением уже существует.");
        }

        LogFeedChange(row, id.HasValue ? localization.FeedEdited : localization.FeedAdded);

        if (ajax && id.HasValue)
            return Ok();

        Response.Headers.Location = SecurityFunctions.HasAccessTo(AdminPanelPages.EditFeed, HttpContext.Items["User"] as User, HttpContext)
            ? AdminPageLocation(AdminPanelPages.EditFeed, row.ID)
            : AdminPageLocation(AdminPanelPages.Feeds);
        return StatusCode(ajax ? 201 : 303);
    }

    private IActionResult DeleteFeed(int? id)
    {
        if (!id.HasValue) return NotFound();
        var row = db.Feeds.Find(id.Value);
        if (row == null) return NotFound();
        db.Feeds.Remove(row);
        try { db.SaveChanges(); }
        catch (DbUpdateConcurrencyException) { return NotFound(); }
        LogFeedChange(row, localization.FeedDeleted);
        return Ok();
    }

    private void LogFeedChange(Feed feed, string action) =>
        LogManagementFunctions.AddAdminPanelLog(db, HttpContext,
            $"{feed.Name}.{feed.Extension} (ID-{feed.ID}): {action}");
}
