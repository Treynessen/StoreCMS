using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Treynessen.AdminPanelTypes;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [NonAction]
        public IActionResult AddPage()
        {
            HttpContext.Items["pageID"] = AdminPanelPages.AddPage;
            HttpContext.Items["UsualPages"] = db.UsualPages.AsNoTracking().OrderBy(item => item.ID).ToArray();
            HttpContext.Items["Templates"] = db.Templates.AsNoTracking().OrderBy(item => item.ID).ToArray();
            return View("Pages/AddPage");
        }
    }
}