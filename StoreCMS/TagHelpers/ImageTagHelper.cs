using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Treynessen.ImagesManagement;
using Microsoft.Extensions.Logging;

namespace Treynessen.TagHelpers
{
    public class ImageTagHelper : TagHelper
    {
        private readonly IWebHostEnvironment env;
        private readonly ILogger<ImageTagHelper> logger;

        public string Src { get; set; }
        public string FullPath { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? MaxWidth { get; set; }
        public int? MaxHeight { get; set; }
        public int? Quality { get; set; }
        public string Alt { get; set; }
        public string Style { get; set; }
        public string Class { get; set; }

        public ImageTagHelper(IWebHostEnvironment env, ILogger<ImageTagHelper> logger = null)
        {
            this.env = env;
            this.logger = logger;
        }

        public override void Process(TagHelperContext context, TagHelperOutput output)
        {
            var settings = new ImagePresentationSettings(Src, FullPath, Width, Height, MaxWidth, MaxHeight, Quality);
            if (!settings.HasSource) return;
            string src = ImagePresentation.ResolveSource(settings, env, logger);
            if (src == null)
            {
                output.SuppressOutput();
                return;
            }

            output.TagName = "img";
            output.Attributes.SetAttribute("src", src);
            if (!string.IsNullOrEmpty(Alt))
                output.Attributes.SetAttribute("alt", Alt);
            if (!string.IsNullOrEmpty(Style))
                output.Attributes.SetAttribute("style", Style);
            if (!string.IsNullOrEmpty(Class))
                output.Attributes.SetAttribute("class", Class);
        }
    }
}
