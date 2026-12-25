using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Database.Context;
using Treynessen.Functions;
using Treynessen.PagesManagement;
using Treynessen.Database.Entities;
using Treynessen.LogManagement;

namespace Treynessen.Controllers
{
    public partial class PageController : Controller
    {
        private static Regex correctUserAgents = new Regex("(?<!(bot|favicon|compatible|preview)(.*)?)(windows nt|linux|android|iphone|mac|os x)(?!(.*)?(bot|favicon|compatible|preview))", RegexOptions.IgnoreCase);

        [NonAction]
        public void SetVisitorInfo(int pageID, PageType pageType)
        {
            using var admission = VisitorStatistics.Shared.TryEnter();
            if (admission == null) return;
            HttpContext.RequestAborted.ThrowIfCancellationRequested();
            // [Комментарий ИИ-агента]: Отдельный scope закрывает SQL-ресурсы и tracker до возврата допуска; HTTP-контекст не сохраняет незавершённую статистику.
            using var scope = HttpContext.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CMSDatabase>();
            Visitor visitor = null;
            // Если в кукисах пользователя хранится информация о последнем заходе, тогда проверяем её
            // Если она равна текущей дате, тогда выполняем поиск посетителя по ID
            if (int.TryParse(HttpContext.Request.Cookies["visitor_id"], out int visitorID))
            {
                try
                {
                    visitor = db.Visitors.FirstOrDefault(v => v.ID == visitorID);
                }
                catch (Exception error) when (!HttpContext.RequestAborted.IsCancellationRequested)
                {
                    RecordStatisticsFailure(pageID, FailureStage.Read, error);
                }
            }
            // Если у пользователя нет информации о последнем визите или, если его ID не был найден в БД, тогда
            // ищем пользователя по IP
            if (visitor == null && correctUserAgents.IsMatch(HttpContext.Request.Headers.UserAgent.ToString()))
            {
                string ip = HttpContext.Connection.RemoteIpAddress.ToString();
                int ipStringHash = OtherFunctions.GetHashFromString(ip);
                visitor = db.Visitors.FirstOrDefault(v => v.IPStringHash == ipStringHash && v.IPAdress == ip);
                // Если пользователь не найден, тогда добавляем его
                if (visitor == null)
                {
                    visitor = new Visitor
                    {
                        IPAdress = ip,
                        IPStringHash = ipStringHash,
                        FirstVisit = DateTime.Now,
                        LastVisit = DateTime.Now
                    };
                    db.Visitors.Add(visitor);
                    try
                    {
                        db.SaveChanges();
                    }
                    catch (DbUpdateException error)
                    {
                        // При одновременных запросах от одного пользователя может быть произведено одновременное добавление посетителя в БД,
                        // поэтому, если выбивает исключение, то отменяем добавление посетителя и производим ещё один поиск в БД
                        db.Entry(visitor).State = EntityState.Detached;
                        visitor = db.Visitors.FirstOrDefault(v => v.IPStringHash == ipStringHash && v.IPAdress == ip);
                        if (!TechnicalLog.IsDatabaseConflict(error) || visitor == null)
                            RecordStatisticsFailure(pageID, FailureStage.DatabaseWrite, error);
                    }
                }
                DateTime dtNow = DateTime.Now;
                DateTime nextDay = new DateTime(dtNow.Year, dtNow.Month, dtNow.Day).AddDays(1);
                CookieOptions cookieOptions = new CookieOptions { MaxAge = nextDay - dtNow };
                HttpContext.Response.Cookies.Append("visitor_id", visitor.ID.ToString(), cookieOptions);
            }
            if (visitor != null)
            {
                visitor.LastVisit = DateTime.Now;
                db.VisitedPages.Add(new VisitedPage
                {
                    VisitedPageId = pageID,
                    PageType = pageType,
                    Visitor = visitor
                });
                db.SaveChanges();
            }
        }
    }
}
