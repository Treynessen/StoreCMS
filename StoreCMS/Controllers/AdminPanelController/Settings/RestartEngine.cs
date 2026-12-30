using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.AdminPanelTypes;
using Treynessen.Hosting;
using Treynessen.LogManagement;
using Treynessen.SettingsManagement;

namespace Treynessen.Controllers;

public partial class AdminPanelController
{
    private IActionResult RestartEngine()
    {
        if (!CanRunCriticalSettingsOperation(AdminPanelPages.RestartEngine))
            return StatusCode(StatusCodes.Status403Forbidden);

        var services = HttpContext.RequestServices;
        var restart = services.GetRequiredService<EngineRestart>();
        if (!string.Equals(Request.Headers[EngineRestart.GenerationHeader], restart.Generation, StringComparison.Ordinal))
            return Conflict(new { error = "engine_generation_changed" });

        lock (ConfigurationHandler.WriteLock)
        {
            var saved = services.GetRequiredService<ConfigurationHandler>().ReadAdminPanelSettings();
            string returnUrl = Request.PathBase.Add(new PathString("/" + saved.RelativePath)).ToUriComponent()
                + "?pageID=" + (int)AdminPanelPages.Settings;
            var result = restart.TryRequest(stop => Response.OnCompleted(() =>
            {
                stop();
                return Task.CompletedTask;
            }));
            if (result == RestartRequestResult.Accepted)
                LogManagementFunctions.TryAddCommittedAdminPanelLog(db, HttpContext, localization.EngineRestartRequested);
            return result switch
            {
                RestartRequestResult.Unavailable => Conflict(new { error = "engine_restart_unavailable" }),
                RestartRequestResult.NotRunning => Conflict(new { error = "engine_not_running" }),
                _ => StatusCode(StatusCodes.Status202Accepted, new { returnUrl })
            };
        }
    }
}
