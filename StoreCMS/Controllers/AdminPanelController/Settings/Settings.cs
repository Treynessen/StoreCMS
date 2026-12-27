using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.AdminPanelTypes;
using Treynessen.SettingsManagement;
using Treynessen.Hosting;
using Treynessen.Security;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [NonAction]
        public IActionResult Settings()
        {
            HttpContext.Items["pageID"] = AdminPanelPages.Settings;
            HttpContext.Items["Templates"] = db.Templates.AsNoTracking().ToArrayAsync().Result;
            ViewData["ActiveAdminPath"] = HttpContext.RequestServices.GetRequiredService<AdminPanelAddress>().RelativePath;
            ViewData["SavedAdminPath"] = HttpContext.RequestServices.GetRequiredService<ConfigurationHandler>().ReadAdminPanelSettings().RelativePath;
            var canEditAdminPath = CanEditAdminPath();
            ViewData["CanEditAdminPath"] = canEditAdminPath;
            ViewData["CanExportDatabaseBackup"] = CanExportDatabaseBackup(GetAuthenticatedUser());
            if (canEditAdminPath && SecurityFunctions.HasAccessTo(
                AdminPanelPages.RestartEngine, GetAuthenticatedUser(), HttpContext))
            {
                var generation = HttpContext.RequestServices.GetRequiredService<EngineRestart>().Generation;
                Response.Headers[EngineRestart.GenerationHeader] = generation;
                ViewData["EngineGeneration"] = generation;
            }
            return View("Settings");
        }
    }
}
