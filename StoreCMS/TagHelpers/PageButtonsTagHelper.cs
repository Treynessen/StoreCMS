using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Treynessen.PagesManagement;

namespace Treynessen.TagHelpers
{
    // Html будет выглядеть следующим образом:
    // <ul class="Class"><li><span>НОМЕР</span></li><li><a>НОМЕР</a></li></ul>
    // где <li><span>НОМЕР</span></li> - неактивная кнопка (текущая страница)
    // <li><a>НОМЕР</a></li> - активная кнопка (следующая и/или предыдущая страница)
    // так же в блоке будут кнопки << и >>, которые перенаправляют на первую или последнюю страницу соответственно

    // Допустим:

    // что текущая кнопка - 1, а общее количество кнопок = 5, тогда
    // наш блок будет выглядеть следующим образом: (без стрелок)
    // |Кнопка 1| |Кнопка 2(актив)| |Кнопка 3(актив)| >>

    // что текущая кнопка - 3, а общее количество кнопок = 5, тогда
    // наш блок будет выглядеть следующим образом: (без стрелок)
    // |Кнопка 1(актив)| |Кнопка 2(актив)| |Кнопка 3| |Кнопка 4(актив)| |Кнопка 5(актив)|

    // что текущая кнопка - 3, а общее количество кнопок = 6, тогда
    // наш блок будет выглядеть следующим образом: (без стрелок)
    // |Кнопка 1(актив)| |Кнопка 2(актив)| |Кнопка 3| |Кнопка 4(актив)| |Кнопка 5(актив)| >>

    // что текущая кнопка - 4, а общее количество кнопок = 6, тогда
    // наш блок будет выглядеть следующим образом:
    // << |Кнопка 2(актив)| |Кнопка 3(актив)| |Кнопка 4| |Кнопка 5(актив)| |Кнопка 6(актив)|

    // что текущая кнопка - 4, а общее количество кнопок = 7, тогда
    // наш блок будет выглядеть следующим образом:
    // << |Кнопка 2(актив)| |Кнопка 3(актив)| |Кнопка 4| |Кнопка 5(актив)| |Кнопка 6(актив)| >>

    // что текущая кнопка - 5, а общее количество кнопок = 5, тогда
    // наш блок будет выглядеть следующим образом: (без стрелок)
    // << |Кнопка 3(актив)| |Кнопка 4(актив)| |Кнопка 5|

    public class PageButtonsTagHelper : TagHelper
    {
        [ViewContext]
        [HtmlAttributeNotBound]
        public ViewContext Context { get; set; }

        public string CurrentPath { get; set; }
        public int? CurrentPage { get; set; }
        public int? PagesCount { get; set; }

        public string Style { get; set; }
        public string Class { get; set; }

        public override void Process(TagHelperContext context, TagHelperOutput output)
        {
            var data = new PageButtonsData(CurrentPath, Context?.HttpContext.Request.QueryString.ToString() ?? string.Empty,
                CurrentPage, PagesCount);
            if (!data.HasButtons)
            {
                output.SuppressOutput();
                return;
            }
            output.TagName = "ul";
            if (!string.IsNullOrEmpty(Class))
                output.Attributes.SetAttribute("class", Class);
            else if (!string.IsNullOrEmpty(Style))
                output.Attributes.SetAttribute("style", Style);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            PageButtonsMarkup.WriteLinks(writer, HtmlEncoder.Default, data);
            output.Content.AppendHtml(writer.ToString());
        }
    }
}
