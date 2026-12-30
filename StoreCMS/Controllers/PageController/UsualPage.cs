using Microsoft.AspNetCore.Mvc;
using Treynessen.Database.Entities;

namespace Treynessen.Controllers
{
    public partial class PageController : Controller
    {
        [NonAction]
        public IActionResult UsualPage(UsualPage usualPage)
        {
            var template = FindPublicTemplate(usualPage.TemplateId);
            return template == null ? Content(usualPage.Content) : RenderPublicTemplate(template, usualPage);
        }
    }
}