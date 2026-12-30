using System.Globalization;
using System.Text.Encodings.Web;
using System.Xml.Linq;
using Treynessen.Database.Entities;
using Treynessen.TemplatesManagement.PublicTemplates;

internal static class E21InterpreterChecks
{
    private const string Prices = "[Product:Price]|[Product:OldPrice]|[Product:Price-Formatted]|[Product:OldPrice-Formatted]|" +
        "[Product:Price-Span]|[Product:OldPrice-Span]|[Product:Price-Formatted-Span]|[Product:OldPrice-Formatted-Span]|" +
        "[Product:PricePair-Span]|[Product:PricePair-Formatted-Span]";
    private static readonly PublicTemplateSet NoChunks = PublicTemplateSet.Create([]);
    private static int checks;

    internal static void Run()
    {
        CheckPrices();
        CheckConditions();
        CheckIterations();
        CheckLimits();
        Console.WriteLine($"PASS E21.1 ({checks} проверок)");
    }

    private static void CheckPrices()
    {
        (ProductPage Product, string Expected)[] samples =
        [
            (new() { Price = uint.MaxValue, OldPrice = 12500 },
                "4294967295|12500|4\u202F294\u202F967\u202F295|12\u202F500|<span>4294967295</span>|<span>12500</span>|" +
                "<span>4\u202F294\u202F967\u202F295</span>|<span>12\u202F500</span>|" +
                "<span>4294967295</span><span>12500</span>|<span>4\u202F294\u202F967\u202F295</span><span>12\u202F500</span>"),
            (new() { Price = 0, OldPrice = uint.MaxValue },
                "0|4294967295|0|4\u202F294\u202F967\u202F295|<span>0</span>|<span>4294967295</span>|" +
                "<span>0</span>|<span>4\u202F294\u202F967\u202F295</span>|<span>0</span><span>4294967295</span>|" +
                "<span>0</span><span>4\u202F294\u202F967\u202F295</span>"),
            (new() { Price = 1000 },
                "1000|0|1\u202F000|0|<span>1000</span>|<span>0</span>|<span>1\u202F000</span>|<span>0</span>|" +
                "<span>1000</span>|<span>1\u202F000</span>"),
            (new(), "0|0|0|0|<span>0</span>|<span>0</span>|<span>0</span>|<span>0</span>|<span>0</span>|<span>0</span>")
        ];
        var savedCulture = CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "ru-RU", "en-US", "fr-FR", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                foreach (var (product, expected) in samples)
                {
                    string label = $"{culture}, {product.Price}/{product.OldPrice}";
                    Equal(expected + "\n", Render(Prices, product), $"HTML {label}");
                    foreach (string extension in new[] { "txt", "yaml" })
                        Equal(expected, Render($"[foreach]{Prices}[/foreach]", rows: [product], extension: extension),
                            $"{extension} {label}");
                    foreach (string extension in new[] { "xml", "yml" })
                    {
                        string xml = Render($"<price>[foreach]{Prices}[/foreach]</price>", rows: [product], extension: extension);
                        Equal($"<price>{expected.Replace("<", "&lt;").Replace(">", "&gt;")}</price>", xml, $"{extension} {label}");
                        Equal(expected, XElement.Parse(xml).Value, $"Текст {extension} {label}");
                    }
                }
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = savedCulture;
        }

        Equal(Prices + "\n", Render(Prices, new CategoryPage()), "Цены вне товарного контекста HTML");
        Equal(Prices, Render(Prices, rows: []), "Цены вне итерации фида");
        const string legacy = "[Product:CurrentPrice]|[Product:CurrentPrice-Formatted]";
        var old = new ProductPage { Price = 12500, OldPrice = 15000 };
        Equal(legacy + "\n", Render(legacy, old), "Удалены прежние подстановки HTML");
        Equal(legacy, Render($"[foreach]{legacy}[/foreach]", rows: [old]), "Удалены прежние подстановки TXT");
    }

    private static void CheckConditions()
    {
        const string flags = "[Product:IfSpecial]S[/Product:IfSpecial][Product:IfNotSpecial]s[/Product:IfNotSpecial]" +
            "[Product:IfDiscount]D[/Product:IfDiscount][Product:IfNoDiscount]d[/Product:IfNoDiscount]";
        var special = new ProductPage { SpecialProduct = true, Price = 1, OldPrice = 1 };
        var discount = new ProductPage { Price = 2, OldPrice = 1 };
        var zero = new ProductPage { SpecialProduct = true, OldPrice = 1000 };
        Equal("SD", Render(flags, special), "Оба прямых условия");
        Equal("sD", Render(flags, discount), "Старая цена ниже текущей");
        Equal("Sd", Render(flags, zero), "Текущая цена равна нулю");
        Equal("sd", Render(flags, new ProductPage { Price = 1 }), "Старая цена равна нулю");
        Equal(flags + "\n", Render(flags), "Условия без модели");
        Equal(flags, Render(flags, rows: []), "Условия в корне фида");

        const string nested = "[Product:IfSpecial][Product:IfNoDiscount]<b>[Product:OldPrice-Formatted]</b>" +
            "[/Product:IfNoDiscount][/Product:IfSpecial]";
        Equal("<b>1\u202F000</b>", Render(nested, zero), "Вложенные условия");
        Equal("", Render(nested, special), "Ложное вложенное условие");
        var chunks = PublicTemplateSet.Create([
            KeyValuePair.Create("outer", PublicTemplateParser.ParseFeed("[#inner]", false)),
            KeyValuePair.Create("inner", PublicTemplateParser.ParseFeed(nested, false))
        ]);
        Equal("<b>1\u202F000</b>", Render("[foreach][#outer][/foreach]", rows: [special, zero], chunks: chunks),
            "Вложенные чанки и условия в фиде");

        const string crossed = "[Product:IfDiscount][Product:IfNotSpecial][Product:Price][/Product:IfDiscount][/Product:IfNotSpecial]";
        const string malformed = "[Product:IfNoDiscount extra][Product:Price][/Product:IfNoDiscount]";
        const string unknown = "[Product:IfUnknownStock][Product:Price][/Product:IfUnknownStock]";
        const string wrongCase = "[Product:Ifnodiscount][Product:Price][/Product:Ifnodiscount]";
        foreach (string invalid in new[] { crossed, malformed, unknown, wrongCase })
            Equal(invalid + "|1\n", Render(invalid + "|[Product:Price]", special), "Ошибочный блок " + invalid);
        Equal("[Product:IfDiscount]1\n", Render("[Product:IfDiscount][Product:Price]", special), "Незакрытый блок");
        Equal("[Product:IfDiscount(1)]\n", Render("[Product:IfDiscount([Product:Price])]", special),
            "Новая подстановка принимает только парную форму");
        const string retired = "[Product:IfStock]D[/Product:IfStock]";
        Equal(retired + "\n", Render(retired, special), "Удалён IfStock");
        Equal("[Product:IfStock]D[/Product:IfStock]", PublicTemplateParser.ConvertLegacyConditions("[Product:IfStock(D)]"),
            "Действующее преобразование legacy сохраняет прежнее имя");
    }

    private static void CheckIterations()
    {
        var yes = new ProductPage { Price = 1000, OldPrice = 1200, PageName = "X" };
        var no = new ProductPage { PageName = "\u202F\t\n" };
        const string padding = " \t\r\n\u202F";
        const string loopBody = padding + "[Product:IfDiscount][Product:Price-Formatted][/Product:IfDiscount]\r\n ";
        Equal("A\n\n" + padding + "1\u202F000\r\n \n\nB", Render("A\n\n[foreach]" + loopBody + "[/foreach]\n\nB",
            rows: [no, yes, no]), "Удаляются только пробельные итерации");
        Equal("AB", Render("A[foreach][/foreach][foreach]" + padding + "[/foreach]B", rows: [no, yes]),
            "Пустая и пробельная итерации");
        Equal("X", Render("[foreach][Product:Name][/foreach]", rows: [no, yes]), "Пробелы из поля в TXT");
        Equal("\u202F&#9;&#10;X", Render("[foreach][Product:Name][/foreach]", rows: [no, yes], extension: "xml"),
            "Оценка пробелов после XML-экранирования");
        Equal(" 1\r\n 2\r\n", Render("[foreach] [Product:IfDiscount][Counter id=2][/Product:IfDiscount]\r\n[/foreach]",
            rows: [no, yes, no, yes]), "Счётчик и форматирование оставшихся итераций");
        Equal(" 1\u202F000 ", Render("[foreach category_id=7] [Product:Price-Formatted] [/foreach]", rows: [no],
            categories: new() { [7] = [yes] }), "Итерация категории");
        const string inactive = "[foreach] \r\n[Product:Price][/foreach]";
        Equal(inactive + "\n", Render(inactive, yes), "Цикл вне фида остаётся исходником");
    }

    private static void CheckLimits()
    {
        string opening = string.Concat(Enumerable.Repeat("[Product:IfNoDiscount]", PublicTemplateParser.MaxConditionDepth));
        string closing = string.Concat(Enumerable.Repeat("[/Product:IfNoDiscount]", PublicTemplateParser.MaxConditionDepth));
        Equal("x", Render(opening + "x" + closing, new ProductPage()), "Предельная глубина условий");
        Throws<PublicTemplateException>(() => Render("[Product:IfDiscount]" + opening + closing + "[/Product:IfDiscount]"),
            "Превышение глубины условий");
        var row = new ProductPage();
        var rows = Enumerable.Repeat(row, 50_000).ToArray();
        Equal("", Render("[foreach] [/foreach]", rows: rows[..^1]), "Пробельные итерации в пределах бюджета узлов");
        Throws<PublicTemplateLimitException>(() => Render("[foreach] [/foreach]", rows: rows), "Пробельные итерации расходуют бюджет узлов");
        Throws<PublicTemplateException>(() => PublicTemplateSet.Create([
            KeyValuePair.Create("cycle", PublicTemplateParser.ParseFeed("[#cycle]", false))
        ]), "Проверка цикла чанков");
        Throws<PublicTemplateException>(() => PublicTemplateSet.Create(Enumerable.Range(0, PublicTemplateSet.MaxChunkDepth + 1)
            .Select(i => KeyValuePair.Create(i.ToString(), PublicTemplateParser.ParseFeed($"[#{i + 1}]", false)))),
            "Превышение глубины чанков");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Throws<OperationCanceledException>(() => Render("[foreach] [/foreach]", rows: [row], token: cancelled.Token),
            "Отмена рендера фида");

        using var duringRender = new CancellationTokenSource();
        using var writer = new CancelOnContentWriter(duringRender);
        var parsed = PublicTemplateParser.ParseFeed("[foreach] [Product:Price] [/foreach]", true);
        var data = new PublicFeedRender(PublicFeedFormat.Text, [row, row], new Dictionary<int, List<ProductPage>>());
        var context = new PublicTemplateContext(null, "/images/products/", TimeProvider.System, HtmlEncoder.Default, Feed: data);
        Throws<OperationCanceledException>(() => PublicTemplateRenderer.Render(parsed, NoChunks, context, writer, duringRender.Token),
            "Потоковый вывод поддерживает отмену внутри итерации");
        Equal(" 0", writer.ToString(), "Записанный префикс итерации при отмене");
    }

    private sealed class CancelOnContentWriter(CancellationTokenSource cancellation) : StringWriter
    {
        public override void Write(ReadOnlySpan<char> buffer)
        {
            base.Write(buffer);
            if (buffer.SequenceEqual("0"))
                cancellation.Cancel();
        }
    }

    private static string Render(string source, Page? model = null, ProductPage[]? rows = null, string extension = "txt",
        PublicTemplateSet? chunks = null, Dictionary<int, List<ProductPage>>? categories = null,
        CancellationToken token = default)
    {
        var format = extension is "xml" or "yml" ? PublicFeedFormat.Xml : PublicFeedFormat.Text;
        var feed = rows is null ? null : new PublicFeedRender(format, rows, categories ?? []);
        var template = feed is null ? PublicTemplateParser.Parse(source) : PublicTemplateParser.ParseFeed(source, true);
        using var writer = new StringWriter();
        PublicTemplateRenderer.Render(template, chunks ?? NoChunks,
            new PublicTemplateContext(model, "/images/products/", TimeProvider.System, HtmlEncoder.Default, Feed: feed),
            writer, token);
        return writer.ToString();
    }

    private static void Equal(string? expected, string? actual, string label)
    {
        if (expected != actual)
            throw new InvalidOperationException($"{label}: ожидалось {expected}, получено {actual}");
        checks++;
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { checks++; return; }
        throw new InvalidOperationException($"{label}: ожидалось исключение {typeof(T).Name}");
    }
}
