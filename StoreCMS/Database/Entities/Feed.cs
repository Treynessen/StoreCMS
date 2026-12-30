namespace Treynessen.Database.Entities;

public sealed class Feed
{
    public int ID { get; set; }
    public string Name { get; set; }
    public string Extension { get; set; }
    public string TemplateSource { get; set; }
}
