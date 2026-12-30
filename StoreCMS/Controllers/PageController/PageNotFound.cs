using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.SettingsManagement;

namespace Treynessen.Controllers
{
    public partial class PageController : Controller
    {
        [HttpGet]
        public IActionResult PageNotFound()
        {
            HttpContext.Response.StatusCode = 404;
            ConfigurationHandler config = HttpContext.RequestServices.GetRequiredService<ConfigurationHandler>();
            return int.TryParse(config.GetConfigValue("PageNotFoundSettings:PageNotFoundTemplateId"), out int id) &&
                FindPublicTemplate(id) is { } template ? RenderPublicTemplate(template) : Content("Page not found");
        }
    }
}