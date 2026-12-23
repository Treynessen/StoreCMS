using System;
using System.IO;

namespace Treynessen.ImagesManagement
{
    public static partial class ImagesManagementFunctions
    {
        public static void DeleteImage(string pathToImageFolder, string imageFullName)
        {
            if (string.IsNullOrEmpty(pathToImageFolder) || string.IsNullOrEmpty(imageFullName))
                return;
            pathToImageFolder = Path.GetFullPath(pathToImageFolder).Replace('\\', '/');
            using (ProductImageOperations.Acquire(pathToImageFolder))
            {
                if (!pathToImageFolder[pathToImageFolder.Length - 1].Equals('/'))
                    pathToImageFolder = pathToImageFolder.Insert(pathToImageFolder.Length, "/");
                if (!Directory.Exists(pathToImageFolder))
                    return;
                string pathToFile = $"{pathToImageFolder}{imageFullName}";
                ProductImageOperations.Invalidate(pathToImageFolder);
                if (File.Exists(pathToFile)) File.Delete(pathToFile);
                // Если у изображения были зависимости (сжатые или ресайзнутые вариации), то удаляем их
                DeleteDependentImages(pathToImageFolder, imageFullName);
            }
        }
    }
}
