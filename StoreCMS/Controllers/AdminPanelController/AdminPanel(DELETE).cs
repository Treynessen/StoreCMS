using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Security;
using Treynessen.Database;
using Treynessen.PagesManagement;
using Treynessen.AdminPanelTypes;
using Treynessen.ImagesManagement;
using Treynessen.Database.Entities;
using Treynessen.FileManagerManagement;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [HttpDelete]
        public async Task<IActionResult> AdminPanel(AdminPanelPages pageID, int? itemID, int? imageID, string path, string imageName = null, string imageToken = null)
        {
            AccessLevelConfiguration accessLevelConfiguration = HttpContext.RequestServices.GetService<AccessLevelConfiguration>();
            HttpContext.Items["AccessLevelConfiguration"] = accessLevelConfiguration;
            User user = GetAuthenticatedUser();
            if (pageID == AdminPanelPages.Exit)
            {
                DatabaseInteraction.Exit(db, user, HttpContext, out int exitStatusCode);
                return StatusCode(exitStatusCode);
            }
            if (user == null)
                return StatusCode(401);
            if (!SecurityFunctions.HasAccessTo(pageID, user, HttpContext))
                return StatusCode(403);

            HttpContext.Items["User"] = user;
            HttpContext.Items["LogLocalization"] = localization;

            switch (pageID)
            {
                case AdminPanelPages.DeletePage:
                    return WithAdminPathReservation(() =>
                    {
                        DatabaseInteraction.DeletePage(db, PageType.Usual, itemID, HttpContext, out bool pageDeleted);
                        return StatusCode(pageDeleted ? 200 : 404);
                    });

                case AdminPanelPages.DeleteCategory:
                    DatabaseInteraction.DeletePage(db, PageType.Category, itemID, HttpContext, out bool categoryDeleted);
                    if (categoryDeleted) return StatusCode(200);
                    else return StatusCode(404);

                case AdminPanelPages.DeleteProduct:
                    DatabaseInteraction.DeleteProduct(db, itemID, HttpContext, out bool productDeleted);
                    if (productDeleted) return StatusCode(200);
                    else return StatusCode(404);

                case AdminPanelPages.DeleteProductImage:
                    return StatusCode(ImagesManagementFunctions.DeleteProductImage(db, itemID, imageName, imageToken, HttpContext));

                case AdminPanelPages.DeleteRedirection:
                    DatabaseInteraction.DeleteRedirection(db, itemID, HttpContext, out bool redirectionDeleted);
                    if (redirectionDeleted) return StatusCode(200);
                    else return StatusCode(404);

                case AdminPanelPages.DeleteFeed:
                    return await ChangePublicTemplatesAsync(() => DeleteFeed(itemID));

                case AdminPanelPages.DeleteTemplate:
                    return await ChangePublicTemplatesAsync(() =>
                    {
                        DatabaseInteraction.DeleteTemplate(db, itemID, HttpContext, out bool templateDeleted);
                        return StatusCode(templateDeleted ? 200 : 404);
                    });

                case AdminPanelPages.DeleteChunk:
                    return await ChangePublicTemplatesAsync(() =>
                    {
                        DatabaseInteraction.DeleteChunk(db, itemID, HttpContext, out bool chunkDeleted);
                        return StatusCode(chunkDeleted ? 200 : 404);
                    });

                case AdminPanelPages.DeleteFileOrFolder:
                    FileManagerManagementFunctions.DeleteFileOrFolder(db, path, HttpContext, out string redirectPath);
                    if (redirectPath == null)
                        return StatusCode(404);
                    else
                    {
                        string redirectUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.FileManager}&path={redirectPath}";
                        HttpContext.Response.Headers.Add("location", redirectUrl);
                        return StatusCode(200);
                    }

                case AdminPanelPages.DeleteUser:
                    DatabaseInteraction.DeleteUser(db, itemID, HttpContext, out int userDeletionStatusCode);
                    return StatusCode(userDeletionStatusCode);

                case AdminPanelPages.DeleteUserType:
                    DatabaseInteraction.DeleteUserType(db, itemID, HttpContext, out bool userTypeDeleted);
                    if (userTypeDeleted) return StatusCode(200);
                    else return StatusCode(404);

                case AdminPanelPages.DeleteSynonymForString:
                    DatabaseInteraction.DeleteSynonymForString(db, itemID, HttpContext, out bool synonymForStringDeleted);
                    if (synonymForStringDeleted) return StatusCode(200);
                    else return StatusCode(404);

                default:
                    return StatusCode(400);
            }
        }
    }
}
