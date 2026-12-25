using System;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Treynessen.Extensions;
using Treynessen.LogManagement;

namespace Treynessen.ImagesManagement
{
    public partial class ImageHandler
    {
        private IWebHostEnvironment env;

        private string pathToImageFolder;
        private string sourceImageName;
        private string sourceImageExtension;
        private string sourceImageFullName;
        private string sourceImageFullPath;

        private bool isExisted = false;

        public ImageHandler(string pathToImage, bool itsFullPath, IWebHostEnvironment env)
        {
            this.env = env;
            if (string.IsNullOrEmpty(pathToImage)) return;
            string storageRoot = Path.GetFullPath(env.GetStorageFolderFullPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string canonical;
            try
            {
                canonical = Path.GetFullPath(itsFullPath ? pathToImage
                    : Path.Combine(storageRoot, pathToImage.TrimStart('/', '\\')));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ProcessingFailure = error;
                ProcessingStage = FailureStage.Validate;
                return;
            }
            // [Комментарий ИИ-агента]: Проверяем канонический путь до чтения файла, метаданных и создания производных.
            if (canonical.Length <= storageRoot.Length
                || !canonical.StartsWith(storageRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            string relative = canonical.Substring(storageRoot.Length);
            if (relative.StartsWith(ProductDeletionFiles.StagingDirectoryName + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) return;
            pathToImage = (itsFullPath ? canonical : relative).Replace('\\', '/');
            if (pathToImage[pathToImage.Length - 1].Equals('/'))
                return;
            pathToImageFolder = pathToImage.Substring(0, pathToImage.LastIndexOf('/') + 1);
            sourceImageName = pathToImage.Substring(pathToImageFolder.Length);
            if (!sourceImageName.Contains("."))
                return;
            sourceImageName = sourceImageName.Substring(0, sourceImageName.LastIndexOf('.'));
            sourceImageExtension = pathToImage.Substring(pathToImageFolder.Length + sourceImageName.Length);
            if ((!sourceImageExtension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                && !sourceImageExtension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                && !sourceImageExtension.Equals(".png", StringComparison.OrdinalIgnoreCase)))
                return;
            if (!itsFullPath)
            {
                if (pathToImageFolder.Length > 0 && pathToImageFolder[0].Equals('/'))
                    pathToImageFolder = pathToImageFolder.Substring(1);
                pathToImageFolder = env.GetStorageFolderFullPath() + pathToImageFolder;
            }
            sourceImageFullName = sourceImageName + sourceImageExtension;
            sourceImageFullPath = pathToImageFolder + sourceImageFullName;
            using (ProductImageOperations.Acquire(pathToImageFolder))
            {
                isExisted = File.Exists(sourceImageFullPath);
                if (!isExisted)
                {
                    ProcessingStage = FailureStage.MissingOriginal;
                    ImagesManagementFunctions.DeleteDependentImages(pathToImageFolder, sourceImageFullName);
                    if (File.Exists(RevisionPath())) File.Delete(RevisionPath());
                }
                else GetSourceImageInfo();
            }
        }
    }
}
