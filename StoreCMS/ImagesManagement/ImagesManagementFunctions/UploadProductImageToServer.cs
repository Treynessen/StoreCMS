using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Treynessen.Extensions;
using Treynessen.Localization;
using Treynessen.LogManagement;
using Treynessen.Database.Context;
using Treynessen.FileManagerManagement;

namespace Treynessen.ImagesManagement
{
    public static partial class ImagesManagementFunctions
    {
        public static void UploadProductImageToServer(CMSDatabase db, IFormFile file, int? itemID, HttpContext context, out bool successfullyUploaded)
        {
            successfullyUploaded = false;
            if (!itemID.HasValue || file == null || file.Length <= 0 || file.Length > SkiaImageCodec.MaxInputBytes) return;
            var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
            if (!db.ProductPages.AsNoTracking().Any(p => p.ID == itemID.Value)) return;
            string folder = $"{env.GetProductsImagesFolderFullPath()}{itemID.Value}/";
            string staging = Path.Combine(env.ContentRootPath, "App_Data", "image-staging");
            Directory.CreateDirectory(staging);
            string temporary = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".tmp");
            string prepared = Path.Combine(folder, ".upload-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                SkiaImageCodec.DecodedImage decoded;
                try
                {
                    using (Stream input = file.OpenReadStream())
                        decoded = SkiaImageCodec.Load(input);
                }
                catch (Exception error) when (error is ImageProcessingException or ArgumentException)
                {
                    TechnicalLog.For(context, "StoreCMS.Images").Record(LogLevel.Information,
                        new TechnicalEvent(TechnicalCode.ImageRejected, Operation.UploadImage, FailureStage.Decode, ObjectId: itemID), error);
                    return;
                }
                using (var source = decoded)
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        source.Save(output, false);
                        output.Flush(true);
                    }
                }
                // [Комментарий ИИ-агента]: Bitmap и слот Skia освобождены до файлового mutex: ImageHandler внутри этого mutex сам ожидает слот декодирования.
                Directory.CreateDirectory(folder);
                // [Комментарий ИИ-агента]: Промежуточное имя .tmp не является оригиналом; последний Move остаётся внутри одного каталога даже при отдельном томе Storage.
                File.Move(temporary, prepared);
                using (ProductImageOperations.Acquire(folder))
                {
                    var product = db.ProductPages.AsNoTracking().FirstOrDefault(p => p.ID == itemID.Value);
                    if (product == null) return;
                    if (string.IsNullOrEmpty(product.Alias) || product.Alias.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || product.Alias.Contains('/') || product.Alias.Contains('\\')) return;
                    Directory.CreateDirectory(folder);
                    string name = FileManagerManagementFunctions.GetUniqueFileOrFolderName(folder, product.Alias, ".jpg");
                    string destination = Path.Combine(folder, name);
                    // [Комментарий ИИ-агента]: Move публикует законченный файл и отказывает при существующей цели; метаданные сохраняются после него.
                    ProductImageOperations.Invalidate(folder);
                    File.Move(prepared, destination);
                    DeleteDependentImages(folder, name);
                    LogManagementFunctions.AddAdminPanelLog(db, context,
                        $"{product.PageName} (ID-{product.ID}): {(context.Items["LogLocalization"] as IAdminPanelLogLocalization)?.ProductImageUploaded}");
                    successfullyUploaded = true;
                }
            }
            catch (NotSupportedException error)
            {
                TechnicalLog.For(context, "StoreCMS.Images").Record(LogLevel.Warning,
                    new TechnicalEvent(TechnicalCode.ImageRejected, Operation.UploadImage, FailureStage.Publish, ObjectId: itemID), error);
            }
            catch (Exception error)
            {
                TechnicalLog.Mark(error, Operation.UploadImage, FailureStage.Publish);
                throw;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                if (File.Exists(prepared)) File.Delete(prepared);
            }
        }
    }
}
