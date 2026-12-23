using System;
using System.IO;
using System.Security.Cryptography;

namespace Treynessen.ImagesManagement
{
    public partial class ImageHandler
    {
        private int? sourceImageWidth;
        private int? sourceImageHeight;
        private SourceRevision pendingRevision;
        public string ProcessingError { get; private set; }

        private void GetSourceImageInfo()
        {
            using var input = new FileStream(sourceImageFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            sourceContentHash = Convert.ToHexString(SHA256.HashData(input));
            var revision = ReadRevision();
            if (revision == null || revision.Hash != sourceContentHash)
            {
                // [Комментарий ИИ-агента]: Путь сохраняется при замене файла, поэтому прежние варианты и ревизию снимаем до подтверждения нового кадра.
                ImagesManagementFunctions.DeleteDependentImages(pathToImageFolder, sourceImageFullName);
                if (File.Exists(RevisionPath())) File.Delete(RevisionPath());
                input.Position = 0;
                try
                {
                    var (width, height) = SkiaImageCodec.ReadDimensions(input);
                    revision = pendingRevision = new SourceRevision { Hash = sourceContentHash, Width = width, Height = height };
                }
                catch (Exception error) when (error is ImageProcessingException || error is ArgumentException || error is NotSupportedException)
                {
                    RejectSource(error);
                    return;
                }
            }
            sourceImageWidth = revision.Width;
            sourceImageHeight = revision.Height;
        }

        private void RejectSource(Exception error)
        {
            ProcessingError = error is ImageProcessingException ? error.Message : error.GetType().Name;
            pendingRevision = null;
            isExisted = false;
        }
    }
}
