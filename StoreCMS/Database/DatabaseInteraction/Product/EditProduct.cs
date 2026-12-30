using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Treynessen.Extensions;
using Treynessen.Functions;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.AdminPanelTypes;
using Treynessen.PagesManagement;
using Treynessen.ImagesManagement;
using Treynessen.Database.Context;
using Treynessen.Database.Entities;

namespace Treynessen.Database
{
    public static partial class DatabaseInteraction
    {
        public static void EditProduct(CMSDatabase db, PageModel model, int? productID, HttpContext context, out bool successfullyCompleted)
        {
            if (model == null || !productID.HasValue)
            {
                successfullyCompleted = false;
                return;
            }
            IWebHostEnvironment env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
            string folder = $"{env.GetProductsImagesFolderFullPath()}{productID.Value}/";
            using (ProductImageOperations.Acquire(folder))
            {
                model.PageType = PageType.Product;
                ProductPage editableProduct = db.ProductPages.AsNoTracking().FirstOrDefault(pp => pp.ID == productID.Value);
                if (editableProduct == null)
                {
                    successfullyCompleted = false;
                    return;
                }
                model.ID = editableProduct.ID;
                model.PreviousPageID = editableProduct.PreviousPageID;
                ProductPage editedProduct = PagesManagementFunctions.PageModelToPage(db, model, context) as ProductPage;
                if (editedProduct == null)
                {
                    successfullyCompleted = false;
                    return;
                }
                if (model.Article == null)
                    editedProduct.Article = editableProduct.Article;
                var plan = new List<(string Source, string Temporary, string Target)>();
                var moved = new List<(string Source, string Target)>();
                if (!editableProduct.Alias.Equals(editedProduct.Alias, StringComparison.Ordinal) && Directory.Exists(folder))
                {
                    // [Комментарий ИИ-агента]: Планируем все семейства до изменений; промежуточные имена исключают коллизии собственных файлов при alias -> alias_2.
                    var pattern = new Regex(@"\A" + Regex.Escape(editableProduct.Alias) + @"(?:_\d+)?(?:_\d+x\d+)?(?:_q\d{1,3})?\.jpg\z");
                    foreach (string source in Directory.GetFiles(folder).Where(p => pattern.IsMatch(Path.GetFileName(p))))
                    {
                        string target = Path.Combine(folder, editedProduct.Alias + Path.GetFileName(source).Substring(editableProduct.Alias.Length));
                        plan.Add((source, Path.Combine(folder, ".edit-" + Guid.NewGuid().ToString("N") + ".tmp"), target));
                    }
                    var sources = new HashSet<string>(plan.Select(p => Path.GetFullPath(p.Source)), StringComparer.OrdinalIgnoreCase);
                    foreach (var item in plan)
                        if (Directory.Exists(item.Target) || (File.Exists(item.Target) && !sources.Contains(Path.GetFullPath(item.Target))))
                            throw new IOException("Целевое имя изображения уже занято.");
                }
                // [Комментарий ИИ-агента]: Товар, URL и шаблон категории сохраняются в одной SQL-транзакции; известный отказ до COMMIT компенсирует все выполненные Move.
                using (var transaction = db.Database.BeginTransaction())
                {
                    bool commitAttempted = false;
                    try
                    {
                        editedProduct.PreviousPage.LastProductTemplate = editedProduct.Template;
                        TrackProductEdit(db, editedProduct, model.InStock, editableProduct.InStock);
                        db.SaveChanges();
                        if (plan.Count > 0) ProductImageOperations.Invalidate(folder);
                        foreach (var item in plan)
                        {
                            File.Move(item.Source, item.Temporary);
                            moved.Add((item.Source, item.Temporary));
                        }
                        foreach (var item in plan)
                        {
                            File.Move(item.Temporary, item.Target);
                            moved.Add((item.Temporary, item.Target));
                        }
                        commitAttempted = true;
                        transaction.Commit();
                    }
                    catch (Exception failure)
                    {
                        // [Комментарий ИИ-агента]: Неизвестный исход COMMIT требует независимой сверки; файлы не откатываем вслепую.
                        if (commitAttempted)
                        {
                            TechnicalLog.Mark(failure, Operation.EditProduct, FailureStage.Commit, CommitOutcome.Unknown);
                            throw;
                        }
                        var errors = new List<Exception> { failure };
                        try { transaction.Rollback(); }
                        catch (Exception rollback)
                        {
                            var error = new AggregateException("Не подтверждён откат БД; требуется сверка товара и файлов.", failure, rollback);
                            TechnicalLog.Mark(error, Operation.EditProduct, FailureStage.Rollback, CommitOutcome.Unknown);
                            throw error;
                        }
                        for (int i = moved.Count - 1; i >= 0; --i)
                        {
                            try { File.Move(moved[i].Target, moved[i].Source); }
                            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { errors.Add(error); }
                        }
                        if (errors.Count > 1)
                        {
                            var error = new AggregateException("Не завершена компенсация EditProduct; сохраните файлы и сверьте товар и файлы.", errors);
                            TechnicalLog.Mark(error, Operation.EditProduct, FailureStage.Compensate, CommitOutcome.RolledBack);
                            throw error;
                        }
                        TechnicalLog.Mark(failure, Operation.EditProduct, FailureStage.DatabaseWrite, CommitOutcome.RolledBack);
                        throw;
                    }
                }
                successfullyCompleted = true;

                LogManagementFunctions.AddAdminPanelLog(
                    db: db,
                    context: context,
                    info: $"{editableProduct.PageName} (ID-{editableProduct.ID.ToString()}): {(context.Items["LogLocalization"] as IAdminPanelLogLocalization)?.ProductEdited}"
                );
            }
        }

        internal static void TrackProductEdit(CMSDatabase db, ProductPage editedProduct, bool? inStock, bool previousInStock)
        {
            editedProduct.InStock = inStock ?? previousInStock;
            var entry = db.ProductPages.Update(editedProduct);
            // [Комментарий ИИ-агента]: При отсутствии поля исключаем столбец из UPDATE, чтобы не затереть сохранённое значение.
            entry.Property(row => row.InStock).IsModified = inStock.HasValue;
        }
    }
}
