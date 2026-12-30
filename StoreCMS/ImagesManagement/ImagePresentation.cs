#nullable enable

using System;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Treynessen.Extensions;
using Treynessen.LogManagement;

namespace Treynessen.ImagesManagement;

internal readonly record struct ImagePresentationSettings(string? Src, string? FullPath,
    int? Width, int? Height, int? MaxWidth, int? MaxHeight, int? Quality)
{
    internal bool HasSource => !string.IsNullOrEmpty(FullPath) || !string.IsNullOrEmpty(Src);
}

internal static class ImagePresentation
{
    internal static string? ResolveSource(ImagePresentationSettings settings, IWebHostEnvironment env, ILogger? logger)
    {
        bool fullPath = !string.IsNullOrEmpty(settings.FullPath);
        if (!settings.HasSource)
            return null;

        try
        {
            string path = fullPath ? settings.FullPath! : settings.Src!;
            string sourceFile = fullPath ? path : Path.Combine(env.GetStorageFolderFullPath(), path.TrimStart('/'));
            using var lease = ProductImageOperations.Acquire(Path.GetDirectoryName(sourceFile));
            var image = new ImageHandler(path, fullPath, env);
            if (settings.Quality.HasValue)
                image.ImageComprassion(settings.Quality.Value);
            image.ImageResizing(settings.Width, settings.Height, settings.MaxWidth, settings.MaxHeight).ApplySettings();
            if (image.RevisionFailure != null)
                logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.ImageRevisionInvalid,
                    Operation.ReadImageRevision, FailureStage.Read), image.RevisionFailure);

            if (!string.IsNullOrEmpty(image.CreatedImageSrc))
                return image.CreatedImageSrc;
            if (image.ProcessingStage != FailureStage.Unspecified)
                logger.Record(LogLevel.Warning, new TechnicalEvent(TechnicalCode.ImageRejected,
                    Operation.GenerateImage, image.ProcessingStage), image.ProcessingFailure);
            return null;
        }
        catch (Exception error)
        {
            // [Комментарий ИИ-агента]: Ошибка обработки изображения подавляет только изображение и сохраняет техническую диагностику.
            logger.Record(LogLevel.Error, new TechnicalEvent(TechnicalCode.ImageFailed, Operation.GenerateImage,
                FailureStage.Publish), error);
            return null;
        }
    }
}
