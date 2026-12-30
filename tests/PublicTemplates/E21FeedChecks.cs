using System.Text.Encodings.Web;
using Treynessen.Database.Entities;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class E21FeedChecks
{
    private static int checks;

    internal static void Run()
    {
        const string retired = "[Product:CurrentPrice]";
        const string pair = "[Product:PricePair-Span]";
        const string bad = "[Product:IfStock] " + retired + "[/Product:IfStfock]";
        const string unknown = "[Product:IfUnknown] " + retired + "[/Product:IfUnknown]";
        const string input = "a\r\n [Product:IfStock]\t" + retired + "[Product:IfPublished]" +
            "[Product:CurrentPrice-Formatted][/Product:IfPublished][/Product:IfStock]\n" + bad + unknown;
        const string expected = "a\r\n [Product:IfDiscount]\t" + pair + "[Product:IfPublished]" +
            "[Product:PricePair-Formatted-Span][/Product:IfPublished][/Product:IfDiscount]\n" + bad + unknown;
        Equal(expected, PublicTemplateParser.ConvertToE21(input), "Структурное преобразование с сохранением байтов");
        Equal(expected, PublicTemplateParser.ConvertToE21(expected), "Повторный вызов не меняет результат");
        Equal("[Product:IfDiscount]\r\n" + pair + "[/Product:IfDiscount]",
            PublicTemplateParser.ConvertToE21("[Product:IfStock(\r\n" + retired + ")]"), "Старые скобки и вложенное поле");
        Equal("[Product:IfStock]x[/Product:IfStock]", PublicTemplateParser.ConvertLegacyConditions("[Product:IfStock(x)]"),
            "Историческое преобразование сохранено");
        Equal("[foreach]\r\n" + pair + "\n[/foreach]", PublicTemplateParser.ConvertToE21("[foreach]\r\n" + retired + "\n[/foreach]", true),
            "Сохранённые переводы строк цикла не меняются");
        Equal("<image alt=\"" + pair + "\" />", PublicTemplateParser.ConvertToE21("<image alt=\"" + retired + "\" />"),
            "Распознанная подстановка в атрибуте");
        Equal("[Product:Images{skip: 0}{left_side: " + pair + "}{right_side: " + pair + "}]",
            PublicTemplateParser.ConvertToE21("[Product:Images{skip: 0}{left_side: " + retired + "}{right_side: " + retired + "}]"),
            "Позиции обеих частей галереи");
        Equal("[product:CurrentPrice] [Product:Price-Formatted] [Product:CurrentPrice-Suffix]",
            PublicTemplateParser.ConvertToE21("[product:CurrentPrice] [Product:Price-Formatted] [Product:CurrentPrice-Suffix]"),
            "Неизвестные имена и действующие цены");
        const string oldFeedBlock = "[Product:IfStock(" + retired + "[Product:Price])]";
        Equal("[foreach]" + oldFeedBlock + "[/foreach]",
            PublicTemplateParser.ConvertToE21("[foreach]" + oldFeedBlock + "[/foreach]", true), "Неисполняемая скобочная форма фида");

        ProductPage[] products =
        [
            new() { ID = 1, Published = true, InStock = false, SpecialProduct = true },
            new() { ID = 2, Published = false, InStock = true, Price = 100, OldPrice = 120 },
            new() { ID = 3, Published = true }
        ];
        var feed = new PublicFeedRender(PublicFeedFormat.Text, products, new Dictionary<int, List<ProductPage>>
        {
            [103] = [products[0], products[1], products[2]]
        });
        var chunks = PublicTemplateSet.Create([
            KeyValuePair.Create("row", PublicTemplateParser.ParseFeed(
                "[Product:IfPublished][Counter id=1]:[Product:ID][/Product:IfPublished]", false))
        ]);
        Equal("1\n2\n3\n", Render("[foreach]\n[Product:ID]\n[/foreach]"), "Один LF после маркера");
        Equal("1\r\n2\r\n3\r\n", Render("[foreach category_id=103]\r\n[Product:ID]\r\n[/foreach]"), "Один CRLF после маркера");
        Equal("123", Render("[foreach][Product:ID][/foreach]"), "Без перевода строки");
        Equal(oldFeedBlock, Render("[foreach category_id=103][Product:IfUnpublished]" + oldFeedBlock +
            "[/Product:IfUnpublished][/foreach]"), "Старая скобочная форма в фиде выводится буквально");
        Equal("\n  1\r\n\n  2\r\n\n  3\r\n", Render("[foreach]\r\n\n  [Product:ID]\r\n[/foreach]"), "Второй перевод, отступы и конец строки сохранены");
        Equal(" \n1 \n2 \n3", Render("[foreach] \n[Product:ID][/foreach]"), "Пробел после маркера сохраняет перевод строки");
        Equal("A\n\n1:1\n1:3\n\nB", Render("A\n\n[foreach]\n[#row]\n[/foreach]\nB"),
            "Чанк использует счётчик в собственной области");
        Equal("1:1\n2:3\n", Render("[foreach]\n[Product:IfPublished][Counter id=1]:[Product:ID]\n[/Product:IfPublished][/foreach]"),
            "Счётчик растёт только в выполненной ветви цикла");
        Equal("~2~", Render("[foreach][Product:IfUnpublished][Product:IfDiscount][Product:IfInStock]~[Product:ID]~[/Product:IfInStock][/Product:IfDiscount][/Product:IfUnpublished][/foreach]"),
            "Вложенные публикация, скидка и наличие");
        const string outside = "[Product:IfPublished] [Product:ID] [/Product:IfPublished]";
        Equal(outside, Render(outside), "Неприменимый контекст фида");
        const string broken = "[foreach category_id=0]\r\n";
        Equal(broken + "1[Product:ID][/foreach]", Render(broken + "[Counter id=2][Product:ID][/foreach]"),
            "Повреждённый маркер и применимый счётчик");
        Equal("", Render("[foreach category_id=999]\n[Product:ID][/foreach]"), "Несуществующая категория");
        Console.WriteLine($"PASS E21.2B ({checks} проверок)");

        string Render(string source)
        {
            using var output = new StringWriter();
            PublicTemplateRenderer.Render(PublicTemplateParser.ParseFeed(source, true), chunks,
                new PublicTemplateContext(null, "/images/products/", TimeProvider.System, HtmlEncoder.Default, Feed: feed),
                output);
            return output.ToString();
        }
    }

    private static void Equal(string expected, string? actual, string label)
    {
        if (expected != actual)
            throw new InvalidOperationException($"{label}: ожидалось {expected}, получено {actual}");
        checks++;
    }
}
