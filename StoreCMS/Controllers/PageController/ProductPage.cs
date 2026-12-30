using Microsoft.AspNetCore.Mvc;
using Treynessen.Database.Entities;

namespace Treynessen.Controllers
{
    public partial class PageController : Controller
    {
        [NonAction]
        public IActionResult ProductPage(ProductPage productPage)
        {
            var template = FindPublicTemplate(productPage.TemplateId);
            return template == null ? Content(productPage.Content) : RenderPublicTemplate(template, productPage);
        }
    }
}