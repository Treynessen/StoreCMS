using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Context;
using Treynessen.SettingsManagement;
using Treynessen.Hosting;
using Treynessen.Database.Entities;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [NonAction]
        public IActionResult EditSettings(CMSDatabase db, SettingsModel model, HttpContext context)
        {
            ConfigurationHandler configurationHandler = context.RequestServices.GetRequiredService<ConfigurationHandler>();
            bool addressChanged = false;
            bool accessChanged;
            lock (ConfigurationHandler.WriteLock)
            {
                if (model == null)
                    return StatusCode(422);
                string adminSegment = null;
                if (model.AdminPath != null || model.ExpectedAdminPath != null
                    || Request.HasFormContentType && (Request.Form.ContainsKey("SettingsModel.AdminPath") ||
                        Request.Form.ContainsKey("SettingsModel.ExpectedAdminPath")))
                {
                    if (!CanEditAdminPath())
                        return StatusCode(403);
                    adminSegment = AdminPanelAddress.Normalize(model.AdminPath);
                    if (adminSegment == null)
                        return UnprocessableEntity(new { error = "admin_path_invalid" });
                    var saved = configurationHandler.ReadAdminPanelSettings();
                    if (!string.Equals(model.ExpectedAdminPath, saved.RelativePath, StringComparison.Ordinal))
                        return Conflict(new { error = "admin_path_changed" });
                    addressChanged = adminSegment != saved.RelativePath;
                    if (addressChanged && context.RequestServices.GetRequiredService<EngineRestart>().HasPendingRequest)
                        return Conflict(new { error = "engine_restart_pending" });
                    if (addressChanged
                        && (AdminPanelAddress.IsSystemOrStoragePath(context.RequestServices.GetRequiredService<IWebHostEnvironment>(), adminSegment)
                            || AdminPanelAddress.IsUsedByPublicContent(db, adminSegment, Request.Host)))
                        return Conflict(new { error = "admin_path_reserved" });
                }
                if (model.AccessSettings == null)
                    return StatusCode(422);
                bool productSubmitted = model.ProductBlockTemplate != null
                    || Request.HasFormContentType && Request.Form.ContainsKey("SettingsModel.ProductBlockTemplate");
                ProductBlock productBlock = productSubmitted ? db.ProductBlocks.Find(0) : null;
                string productSource = model.ProductBlockTemplate ?? "";
                bool productChanged = productSubmitted && !string.Equals(productSource.ReplaceLineEndings("\n"),
                    (productBlock?.TemplateSource ?? "").ReplaceLineEndings("\n"), StringComparison.Ordinal);
                if (productChanged)
                    PublicTemplateEdit.ValidateProductBlock(context, productSource);
                accessChanged = configurationHandler.ChangeConfigFile(model, adminSegment);
                if (productChanged)
                {
                    if (productBlock == null)
                        db.ProductBlocks.Add(new ProductBlock { ID = 0, TemplateSource = productSource });
                    else
                        productBlock.TemplateSource = productSource;
                    db.SaveChanges();
                }
            }
            LogManagementFunctions.AddAdminPanelLog(
                db: db,
                context: context,
                info: (context.Items["LogLocalization"] as IAdminPanelLogLocalization)?.SettingsEdited
            );
            if (addressChanged)
                LogManagementFunctions.TryAddCommittedAdminPanelLog(db, context, localization.AdminPanelAddressEdited);
            if (accessChanged)
                LogManagementFunctions.TryAddCommittedAdminPanelLog(db, context, localization.AccessLevelsEdited);
            return StatusCode(200);
        }
    }
}
