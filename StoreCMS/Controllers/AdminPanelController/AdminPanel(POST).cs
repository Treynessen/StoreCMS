using System.Threading.Tasks;
using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Security;
using Treynessen.Database;
using Treynessen.AdminPanelTypes;
using Treynessen.Database.Entities;
using Treynessen.FileManagerManagement;
using Treynessen.SettingsManagement;
using Treynessen.TemplatesManagement.PublicTemplates;

namespace Treynessen.Controllers
{
    public partial class AdminPanelController : Controller
    {
        [HttpPost]
        public async Task<IActionResult> AdminPanel(Model model, LoginFormModel loginFormModel, string backupRequestId)
        {
            HttpContext.Items["LogLocalization"] = localization;
            User user = null;

            if (model.PageId == AdminPanelPages.LoginForm)
            {
                if (SecurityFunctions.IsValidLoginFormData(db, loginFormModel, HttpContext, out user))
                {
                    return StatusCode(DatabaseInteraction.AddConnectedUser(db, user, HttpContext) ? 200 : 409);
                }
                else return StatusCode(401);
            }

            AccessLevelConfiguration accessLevelConfiguration = HttpContext.RequestServices.GetService<AccessLevelConfiguration>();
            HttpContext.Items["AccessLevelConfiguration"] = accessLevelConfiguration;
            user = GetAuthenticatedUser();
            if (user == null)
                return StatusCode(401);
            if (model.PageId == AdminPanelPages.ChangeInitialPassword)
                return ChangeInitialPassword(user, model.UserModel);
            if (!SecurityFunctions.HasAccessTo(model.PageId, user, HttpContext))
                return StatusCode(403);

            HttpContext.Items["User"] = user;

            if (model.PageId == AdminPanelPages.DownloadDatabaseBackup)
                return await DownloadDatabaseBackupAsync(user, backupRequestId);

            if (model.PageId is AdminPanelPages.AddFeed or AdminPanelPages.EditFeed
                or AdminPanelPages.AddTemplate or AdminPanelPages.EditTemplate
                or AdminPanelPages.AddChunk or AdminPanelPages.EditChunk
                || model.PageId == AdminPanelPages.EditSettings && (model.SettingsModel?.ProductBlockTemplate != null
                    || Request.HasFormContentType && Request.Form.ContainsKey("SettingsModel.ProductBlockTemplate")))
                return await ChangePublicTemplatesAsync(() => DispatchAdminPost(model));

            return CanOccupyAdminPath(model.PageId)
                ? WithAdminPathReservation(() => DispatchAdminPost(model))
                : DispatchAdminPost(model);
        }

        private Task<IActionResult> ChangePublicTemplatesAsync(Func<IActionResult> change) =>
            HttpContext.RequestServices.GetRequiredService<PublicTemplateCatalog>().EditAsync(db, HttpContext,
                HttpContext.RequestServices.GetRequiredService<ConfigurationHandler>().DbConfiguration["ConnectionString"], change);

        private IActionResult DispatchAdminPost(Model model)
        {
            if (model.PageId is AdminPanelPages.AddProduct or AdminPanelPages.EditProduct &&
                ModelState.GetFieldValidationState("PageModel.InStock") == ModelValidationState.Invalid)
                return StatusCode(422);

            switch (model.PageId)
            {
                case AdminPanelPages.AddPage:
                    model.PageModel.PageType = PagesManagement.PageType.Usual;
                    DatabaseInteraction.AddPage(db, model.PageModel, HttpContext, out bool pageAdded);
                    if (pageAdded)
                    {
                        string createdPageUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditPage}&itemID={model.PageModel.ID}";
                        HttpContext.Response.Headers.Add("location", createdPageUrl);
                        return StatusCode(201);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditPage:
                    model.PageType = PagesManagement.PageType.Usual;
                    DatabaseInteraction.EditPage(db, model, HttpContext, out bool pageEdited);
                    if (pageEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddCategory:
                    model.PageModel.PageType = PagesManagement.PageType.Category;
                    DatabaseInteraction.AddPage(db, model.PageModel, HttpContext, out bool categoryAdded);
                    if (categoryAdded)
                    {
                        string createdCategoryUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditCategory}&itemID={model.PageModel.ID}";
                        HttpContext.Response.Headers.Add("location", createdCategoryUrl);
                        return StatusCode(201);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditCategory:
                    model.PageType = PagesManagement.PageType.Category;
                    DatabaseInteraction.EditPage(db, model, HttpContext, out bool categoryEdited);
                    if (categoryEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddProduct:
                    DatabaseInteraction.AddProduct(db, model.PageModel, model.itemID, HttpContext, out bool productAdded);
                    if (productAdded)
                    {
                        string createdProductUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditProduct}&itemID={model.PageModel.ID}";
                        HttpContext.Response.Headers.Add("location", createdProductUrl);
                        return StatusCode(201);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditProduct:
                    DatabaseInteraction.EditProduct(db, model.PageModel, model.itemID, HttpContext, out bool productEdited);
                    if (productEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddRedirection:
                    DatabaseInteraction.AddRedirection(db, model.RedirectionModel, HttpContext, out bool redirectionAdded);
                    if (redirectionAdded) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.EditRedirection:
                    DatabaseInteraction.EditRedirection(db, model.itemID, model.RedirectionModel, HttpContext, out bool redirectionEdited);
                    if (redirectionEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddFeed:
                    return SaveFeed(null, model.FeedModel);
                case AdminPanelPages.EditFeed:
                    return model.itemID.HasValue ? SaveFeed(model.itemID, model.FeedModel) : NotFound();

                case AdminPanelPages.AddTemplate:
                    DatabaseInteraction.AddTemplate(db, model.TemplateModel, HttpContext, out bool templateAdded);
                    if (templateAdded)
                    {
                        string createdTemplateUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditTemplate}&itemID={model.TemplateModel.ID}";
                        HttpContext.Response.Headers.Add("location", createdTemplateUrl);
                        return StatusCode(201);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditTemplate:
                    DatabaseInteraction.EditTemplate(db, model.itemID, model.TemplateModel, HttpContext, out bool templateEdited);
                    if (templateEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddChunk:
                    DatabaseInteraction.AddChunk(db, model.TemplateModel, HttpContext, out bool chunkAdded);
                    if (chunkAdded)
                    {
                        string createdChunkUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditChunk}&itemID={model.TemplateModel.ID}";
                        HttpContext.Response.Headers.Add("location", createdChunkUrl);
                        return StatusCode(201);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditChunk:
                    DatabaseInteraction.EditChunk(db, model.itemID, model.TemplateModel, HttpContext, out bool chunkEdited);
                    if (chunkEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.CreateFolder:
                    FileManagerManagementFunctions.CreateFolder(db, model.Path, model.Name, HttpContext, out bool folderCreated);
                    if (folderCreated) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.CreateStyle:
                    FileManagerManagementFunctions.CreateCssFile(db, model.Path, model.Name, HttpContext, out bool styleFileCreated);
                    if (styleFileCreated) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.CreateScript:
                    FileManagerManagementFunctions.CreateScriptFile(db, model.Path, model.Name, HttpContext, out bool scriptFileCreated);
                    if (scriptFileCreated) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.EditStyle:
                    FileManagerManagementFunctions.EditCssFile(db, model.Path, model.StyleModel, HttpContext, out string editedStylePath, out bool cssFileEdited);
                    if (cssFileEdited)
                    {
                        string editedCssFileUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditStyle}&path={editedStylePath}";
                        HttpContext.Response.Headers.Add("location", editedCssFileUrl);
                        return StatusCode(200);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.EditScript:
                    FileManagerManagementFunctions.EditScriptFile(db, model.Path, model.StyleModel, HttpContext, out string editedScriptPath, out bool scriptFileEdited);
                    if (scriptFileEdited)
                    {
                        string editedScriptFileUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}{HttpContext.Request.Path}?pageID={(int)AdminPanelPages.EditScript}&path={editedScriptPath}";
                        HttpContext.Response.Headers.Add("location", editedScriptFileUrl);
                        return StatusCode(200);
                    }
                    else return StatusCode(422);

                case AdminPanelPages.AddUser:
                    DatabaseInteraction.AddUser(db, model.UserModel, HttpContext, out int userAdditionStatusCode, out string userAdditionError);
                    return UserValidationResult(userAdditionStatusCode, userAdditionError);

                case AdminPanelPages.EditUser:
                    DatabaseInteraction.EditUser(db, model.itemID, model.UserModel, HttpContext, out int userEditionStatusCode, out string userEditionError);
                    return UserValidationResult(userEditionStatusCode, userEditionError);

                case AdminPanelPages.AddUserType:
                    DatabaseInteraction.AddUserType(db, model.UserTypeModel, HttpContext, out bool userTypeAdded);
                    if (userTypeAdded) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.EditUserType:
                    DatabaseInteraction.EditUserType(db, model.itemID, model.UserTypeModel, HttpContext, out bool userTypeEdited);
                    if (userTypeEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.AddSynonymForString:
                    DatabaseInteraction.AddSynonymForString(db, model.SynonymForStringModel, HttpContext, out bool synonymForStringAdded);
                    if (synonymForStringAdded) return StatusCode(201);
                    else return StatusCode(422);

                case AdminPanelPages.EditSynonymForString:
                    DatabaseInteraction.EditSynonymForString(db, model.itemID, model.SynonymForStringModel, HttpContext, out bool synonymForStringEdited);
                    if (synonymForStringEdited) return StatusCode(200);
                    else return StatusCode(422);

                case AdminPanelPages.EditUserData:
                    DatabaseInteraction.EditUserData(db, model.UserModel, HttpContext, out int userDataEditionStatusCode, out string userDataEditionError);
                    return UserValidationResult(userDataEditionStatusCode, userDataEditionError);

                case AdminPanelPages.EditSettings:
                    return EditSettings(db, model.SettingsModel, HttpContext);
                case AdminPanelPages.DismissAdminPathRecommendation:
                    return DismissAdminPathRecommendation();
                case AdminPanelPages.RestartEngine:
                    return RestartEngine();

                default:
                    return StatusCode(400);
            }
        }
    }
}
