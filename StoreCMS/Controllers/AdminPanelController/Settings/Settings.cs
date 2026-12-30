using Microsoft.AspNetCore.Mvc;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.AdminPanelTypes;
using Treynessen.SettingsManagement;
using Treynessen.Hosting;
using Treynessen.Security;
using Treynessen.Database.Backup;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [NonAction]
        public IActionResult Settings()
        {
            HttpContext.Items["pageID"] = AdminPanelPages.Settings;
            HttpContext.Items["Templates"] = db.Templates.AsNoTracking().OrderBy(item => item.ID).ToArrayAsync().Result;
            ViewData["ProductBlockSource"] = HttpContext.Features.Get<PublicTemplateSnapshot>()?.ProductBlockSource;
            ViewData["ActiveAdminPath"] = HttpContext.RequestServices.GetRequiredService<AdminPanelAddress>().RelativePath;
            ViewData["SavedAdminPath"] = HttpContext.RequestServices.GetRequiredService<ConfigurationHandler>().ReadAdminPanelSettings().RelativePath;
            var canEditAdminPath = CanEditAdminPath();
            ViewData["CanEditAdminPath"] = canEditAdminPath;
            var user = GetAuthenticatedUser();
            bool systemUser = DatabaseBackupAccess.IsSystemUser(db, user);
            ViewData["CanExportDatabaseBackup"] = systemUser &&
                SecurityFunctions.HasAccessTo(AdminPanelPages.DownloadDatabaseBackup, user, HttpContext);
            bool canRestore = systemUser &&
                SecurityFunctions.HasAccessTo(AdminPanelPages.RestoreDatabaseBackup, user, HttpContext);
            ViewData["CanRestoreDatabaseBackup"] = canRestore;
            if (canRestore)
            {
                var restart = HttpContext.RequestServices.GetRequiredService<EngineRestart>();
                ViewData["BackupGeneration"] = restart.Generation;
                ViewData["BackupCanRestore"] = restart.CanRequest;
                ViewData["BackupEndpoint"] = HttpContext.Request.PathBase.Add(
                    new Microsoft.AspNetCore.Http.PathString("/" + ViewData["ActiveAdminPath"] + DatabaseBackupHttp.Suffix)).ToUriComponent();
            }
            if (CanRunCriticalSettingsOperation(AdminPanelPages.RestartEngine))
            {
                var generation = HttpContext.RequestServices.GetRequiredService<EngineRestart>().Generation;
                Response.Headers[EngineRestart.GenerationHeader] = generation;
                ViewData["EngineGeneration"] = generation;
            }
            return View("Settings");
        }
    }
}
