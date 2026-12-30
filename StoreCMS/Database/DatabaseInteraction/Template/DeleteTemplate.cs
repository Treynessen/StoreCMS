using System.Linq;
using Microsoft.AspNetCore.Http;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;

namespace Treynessen.Database
{
    public static partial class DatabaseInteraction
    {
        public static void DeleteTemplate(CMSDatabase db, int? itemID, HttpContext context, out bool successfullyDeleted)
        {
            if (!itemID.HasValue)
            {
                successfullyDeleted = false;
                return;
            }
            Template template = db.Templates.FirstOrDefault(t => t.ID == itemID);
            if (template == null)
            {
                successfullyDeleted = false;
                return;
            }

            // Удаляем ссылку на шаблон у страниц, которые использовали его
            var usualPages = db.UsualPages.Where(up => up.TemplateId == template.ID).ToList();
            var categoryPages = db.CategoryPages.Where(cp => cp.TemplateId == template.ID).ToList();
            var productPages = db.ProductPages.Where(pp => pp.TemplateId == template.ID).ToList();
            foreach (var up in usualPages)
                up.TemplateId = null;
            foreach (var cp in categoryPages)
                cp.TemplateId = null;
            foreach (var pp in productPages)
                pp.TemplateId = null;
            foreach (var category in db.CategoryPages.Where(cp => cp.LastProductTemplateID == template.ID).ToList())
                category.LastProductTemplateID = null;

            db.Templates.Remove(template);
            db.SaveChanges();
            successfullyDeleted = true;
            LogManagementFunctions.AddAdminPanelLog(
                db: db,
                context: context,
                info: $"{template.Name} (ID-{template.ID.ToString()}): {(context.Items["LogLocalization"] as IAdminPanelLogLocalization)?.TemplateDeleted}"
            );
        }
    }
}