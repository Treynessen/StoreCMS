using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.AdminPanelTypes;
using Treynessen.Security;
using Treynessen.SettingsManagement;

namespace Treynessen.Controllers;

public partial class AdminPanelController
{
    private bool CanEditAdminPath() => CanRunCriticalSettingsOperation(AdminPanelPages.ChangeAdminPanelAddress);

    private bool CanRunCriticalSettingsOperation(AdminPanelPages operation)
    {
        var user = GetAuthenticatedUser();
        return user?.UserType?.AccessLevel == AccessLevel.VeryHigh
            && SecurityFunctions.HasAccessTo(AdminPanelPages.Settings, user, HttpContext)
            && SecurityFunctions.HasAccessTo(AdminPanelPages.EditSettings, user, HttpContext)
            && SecurityFunctions.HasAccessTo(operation, user, HttpContext);
    }

    private void PrepareAdminPathRecommendation()
    {
        var services = HttpContext.RequestServices;
        if (!CanEditAdminPath() || services.GetRequiredService<AdminPanelAddress>().RelativePath != AdminPanelAddress.Default)
            return;

        var saved = services.GetRequiredService<ConfigurationHandler>().ReadAdminPanelSettings();
        ViewData["ShowAdminPathRecommendation"] = saved.RelativePath == AdminPanelAddress.Default && !saved.RecommendationDismissed;
    }

    private IActionResult DismissAdminPathRecommendation()
    {
        if (!CanEditAdminPath()) return StatusCode(403);
        var services = HttpContext.RequestServices;
        if (services.GetRequiredService<AdminPanelAddress>().RelativePath != AdminPanelAddress.Default)
            return StatusCode(409);

        return services.GetRequiredService<ConfigurationHandler>().DismissAdminPathRecommendation()
            ? StatusCode(200) : StatusCode(409);
    }

    private IActionResult WithAdminPathReservation(Func<IActionResult> mutation)
    {
        lock (ConfigurationHandler.WriteLock)
        {
            try { return mutation(); }
            catch (AdminPanelPathConflictException)
            {
                return Conflict(new { error = "admin_path_reserved" });
            }
        }
    }

    private static bool CanOccupyAdminPath(AdminPanelPages? page) => page is
        AdminPanelPages.AddPage or AdminPanelPages.EditPage or
        AdminPanelPages.AddCategory or AdminPanelPages.EditCategory or
        AdminPanelPages.AddProduct or AdminPanelPages.EditProduct or
        AdminPanelPages.AddRedirection or AdminPanelPages.EditRedirection or AdminPanelPages.CreateFolder;
}
