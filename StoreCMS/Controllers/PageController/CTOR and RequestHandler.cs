using Microsoft.AspNetCore.Mvc;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;
using System;
using Microsoft.Extensions.Logging;
using Treynessen.LogManagement;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.SettingsManagement;

namespace Treynessen.Controllers
{
    public partial class PageController : Controller
    {
        private CMSDatabase db;

        public PageController(CMSDatabase db)
        {
            this.db = db;
        }

        [HttpGet]
        public IActionResult RequestHandler(PageControllerModel model)
        {
            Page page = HttpContext.Items["RequestedPage"] as Page;
            switch (page)
            {
                case UsualPage up:
                    TrySetVisitorInfo(up.ID, PagesManagement.PageType.Usual);
                    return UsualPage(up);
                case CategoryPage cp:
                    TrySetVisitorInfo(cp.ID, PagesManagement.PageType.Category);
                    return CategoryPage(cp, model);
                case ProductPage pp:
                    TrySetVisitorInfo(pp.ID, PagesManagement.PageType.Product);
                    return ProductPage(pp);
                default:
                    var target = HttpContext.Items["Redirection"] as string;
                    var address = HttpContext.RequestServices.GetRequiredService<AdminPanelAddress>();
                    return AdminPanelAddress.RedirectsTo(target, address.RelativePath, Request.Host)
                        ? PageNotFound() : Redirect(target);
            }
        }

        private void TrySetVisitorInfo(int pageId, PagesManagement.PageType pageType)
        {
            try { SetVisitorInfo(pageId, pageType); }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { }
            catch (Exception error) { RecordStatisticsFailure(pageId, FailureStage.DatabaseWrite, error); }
        }

        private void RecordStatisticsFailure(int pageId, FailureStage stage, Exception error) =>
            TechnicalLog.For(HttpContext, "StoreCMS.Statistics").Record(LogLevel.Warning,
                new TechnicalEvent(TechnicalCode.VisitorStatisticsFailed, Operation.Statistics, stage, ObjectId: pageId), error);
    }
}
