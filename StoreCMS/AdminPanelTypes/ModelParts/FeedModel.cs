using System.ComponentModel.DataAnnotations;

namespace Treynessen.AdminPanelTypes;

public sealed class FeedModel
{
    public int ID { get; set; }
    public string Name { get; set; }
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string Extension { get; set; }

    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string TemplateSource { get; set; }
}
