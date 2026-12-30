using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Treynessen.Database.Entities;
using Treynessen.TemplatesManagement.PublicTemplates;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

if (args is ["--e21.3-faults"])
{
    await E21BackupChecks.RunAsync();
    return;
}

if (args is ["--e21.2b"])
{
    E21FeedChecks.Run();
    return;
}

if (args is ["--e21.2a"])
{
    await E21StockChecks.RunAsync();
    return;
}

if (args is ["--e21.1"])
{
    E21InterpreterChecks.Run();
    return;
}

if (args is ["--template-context", var fixtureRoot])
{
    TemplateContextChecks.Run(fixtureRoot);
    return;
}

if (args is ["--conditions", var conditionCluster, var conditionConfig])
{
    await ConditionalBlockChecks.RunAsync(conditionCluster, conditionConfig);
    return;
}

if (args is ["--article", var articleCluster, var articleConfig])
{
    try { await ProductArticleChecks.RunAsync(articleCluster, articleConfig); }
    catch (Stage3Checks.CheckFailed error) { Console.Error.WriteLine("FAIL " + error.Message); Environment.ExitCode = 1; }
    catch (Exception error)
    {
        var pg = error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException;
        Console.Error.WriteLine("FAIL " + error.GetType().Name + "/" + pg?.SqlState + "\n" + error.StackTrace);
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--stage4", var cluster, var original, var site, var config])
{
    try { await Stage4Checks.RunAsync(cluster, original, site, config); }
    catch (Stage3Checks.CheckFailed error) { Console.Error.WriteLine("FAIL " + error.Message); Environment.ExitCode = 1; }
    catch (Exception error)
    {
        var pg = error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException;
        Console.Error.WriteLine("FAIL " + error.GetType().Name + "/" + pg?.SqlState + "\n" + error.StackTrace);
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length is 2 or 3 && args[0] == "--stage3-postgres")
{
    try { await Stage3Checks.RunAsync(args[1], args.Length == 3 ? args[2] : null); }
    catch (Stage3Checks.CheckFailed error)
    {
        Console.Error.WriteLine("FAIL " + error.Message);
        Environment.ExitCode = 1;
    }
    catch (Exception error)
    {
        var postgres = error as Npgsql.PostgresException ?? error.InnerException as Npgsql.PostgresException;
        Console.Error.WriteLine("FAIL " + error.GetType().Name + "/" + postgres?.SqlState + "\n" + error.StackTrace);
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--site-template-context", var siteBackup, var fixtureDirectory])
{
    TemplateContextChecks.CompareSite(siteBackup, fixtureDirectory);
    return;
}

if (args is ["--scan-site", var backupPath, var siteRoot])
{
    SiteCorpus.Scan(backupPath, siteRoot);
    return;
}

await using var legacy = new LegacyRazorBaseline();
var noChunks = PublicTemplateSet.Create([]);
var fixedTime = new FixedClock(new DateTimeOffset(2026, 12, 28, 4, 5, 6, TimeSpan.Zero));
var product = new ProductPage
{
    ID = 7, Title = "Заголовок <b>HTML</b>", PageName = "Сад", Alias = "a&b\"c",
    RequestPath = "/catalog/a?x=1&y=2", BreadcrumbsHtml = "<a>Каталог</a>",
    Content = "<em>Текст [Product:Name] @mail</em>", PageDescription = "описание & детали",
    PageKeywords = "ключ", IsIndex = true, IsFollow = false,
    Price = 12500, OldPrice = 15000, ShortDescription = "<i>описание</i>",
    Barcode = "42&7", SpecialProduct = true
};
var ordinaryPage = new UsualPage { PageName = "Обычная", IsFollow = true };
var regularPrice = new ProductPage { Price = 300, OldPrice = 0, SpecialProduct = false };
var zeroPrice = new ProductPage { Price = 0, OldPrice = 100, SpecialProduct = true };

string Render(string? source, Page? model = null, PublicTemplateSet? chunks = null) =>
    RenderParsed(PublicTemplateParser.Parse(source), model, chunks ?? noChunks);

string RenderParsed(ParsedPublicTemplate template, Page? model, PublicTemplateSet chunks,
    CancellationToken token = default, TimeProvider? clock = null)
{
    using var output = new StringWriter(CultureInfo.InvariantCulture);
    PublicTemplateRenderer.Render(template, chunks,
        new PublicTemplateContext(model, legacy.ProductImagesUrlPrefix, clock ?? fixedTime, HtmlEncoder.Default), output, token);
    return output.ToString();
}

var fixtures = new (string Name, string? Source, Page? Model, string Output)[]
{
    ("null_source", null, null, ""),
    ("empty_source", "", product, ""),
    ("literal", "\t<section>Текст @@mail [unknown]</section>\r\n<!-- [missing] -->", null,
        "\t<section>Текст @@mail [unknown]</section>\r\n<!-- [missing] -->\n"),
    ("page_fields", "[Page:Title]|[Page:Name]|[Page:Url]|[Page:Breadcrumbs]|[Page:Content]|" +
        "[Page:Description]|[Page:Keywords]|[Page:RobotsIndex]|[Page:RobotsFollow]", product,
        "Заголовок <b>HTML</b>|Сад|/catalog/a?x=1&y=2|<a>Каталог</a>|<em>Текст [Product:Name] @mail</em>|" +
        "описание & детали|ключ|index|nofollow\n"),
    ("missing_fields", "[Page:Title]|[Page:Name]|[Page:RobotsIndex]|[Product:Price]|[Product:Barcode]", null, "||||\n"),
    ("page_model", "[Page:Name]|[Page:RobotsIndex]|[Page:RobotsFollow]|[Product:Name]|[Product:MainImageUrl]", ordinaryPage,
        "Обычная|noindex|follow||\n"),
    ("product_fields", "[Product:Name]|[Product:ShortDescription]|[Product:Price]|[Product:OldPrice]|" +
        "[Product:CurrentPrice]|[Product:Price-Formatted]|[Product:OldPrice-Formatted]|[Product:CurrentPrice-Formatted]|" +
        "[Product:Barcode]|<img src=\"[Product:MainImageUrl]\">", product,
        "Сад|<i>описание</i>|12500|15000|<span>12500</span><span>15000</span>|12&thinsp;500|15&thinsp;000|" +
        "<span>12&thinsp;500</span><span>15&thinsp;000</span>|42&7|<img src=\"/images/products/7/a&amp;b&quot;c.jpg\">\n"),
    ("single_price", "[Product:CurrentPrice]|[Product:CurrentPrice-Formatted]", regularPrice, "<span>300</span>|<span>300</span>\n"),
    ("nested_conditions", "a[Product:IfSpecial(хит [Product:IfStock([Product:Name])] @mail)]b", product, "aхит Сад @mailb\n"),
    ("stock_false", "a[Product:IfSpecial(хит[Product:IfStock(акция)])]b", zeroPrice, "aхитb\n"),
    ("special_false", "a[Product:IfSpecial(хит[Product:IfStock(акция)])]b", regularPrice, "ab\n"),
    ("no_product", "a[Product:IfStock(акция)]b[Product:IfSpecial(хит)]c", ordinaryPage, "abc\n"),
    ("condition_only", "[Product:IfSpecial(вывод)]", regularPrice, ""),
    ("condition_indent", "  [Product:IfSpecial(да)]  ", product, "да"),
    ("condition_line", "  [Product:IfSpecial(да)]\r\nnext", product, "даnext\n"),
    ("condition_after_markup", "a[Product:IfSpecial(да)]\nnext", product, "aдаnext\n"),
    ("condition_before_markup", "  [Product:IfSpecial(да)]  x", product, "да  x\n"),
    ("condition_twice", "[Product:IfSpecial(да)] [Product:IfSpecial(да)]", product, "да да"),
    ("empty_condition", "L[Product:IfSpecial()]R", product, "LR\n"),
    ("counter_only", "[Counter id=2]", null, "1"),
    ("counter_line", "a\n  [Counter id=2]\n  b", null, "a\n1  b\n"),
    ("counter_scope", "[Counter id=2] / [Counter id=02] / [Counter id=3] / [Counter id=2]", null, "1 / 2 / 1 / 3"),
    ("conditional_literal", "[Product:IfSpecial(<b>строка\r\nкавычка \" и \\ и @</b>)]", product,
        "<b>строка\r\nкавычка \" и \\ и @</b>"),
    ("ordinal_names", "[page:Name] [Page:Name] [[Page:Name]] [Category:PageButtons]", ordinaryPage,
        "[page:Name] Обычная [Обычная] [Category:PageButtons]\n")
};

var baselineFailures = new List<string>();
foreach (var fixture in fixtures)
{
    string baseline = await legacy.RenderSource(fixture.Name, fixture.Source, fixture.Model);
    string actual = Render(PublicTemplateParser.ConvertToE21(fixture.Source), fixture.Model);
    string expected = fixture.Name switch
    {
        "missing_fields" => fixture.Source + "\n",
        "page_model" => "Обычная|noindex|follow|[Product:Name]|[Product:MainImageUrl]\n",
        "no_product" => PublicTemplateParser.ConvertToE21(fixture.Source) + "\n",
        "product_fields" => baseline.Replace("&thinsp;", "\u202F", StringComparison.Ordinal),
        _ => baseline
    };
    if (fixture.Output != baseline || expected != actual)
        baselineFailures.Add($"{fixture.Name}: эталон {JsonSerializer.Serialize(fixture.Output)}, " +
            $"Razor {JsonSerializer.Serialize(baseline)}, шаблонизатор {JsonSerializer.Serialize(actual)}");
}
if (baselineFailures.Count > 0)
    throw new InvalidOperationException(string.Join(Environment.NewLine, baselineFailures));
Console.WriteLine($"PASS: {fixtures.Length} зафиксированных эталонов HTML из текущего генератора и Razor.");

const string dateSource = "[YEAR]|[MONTH]|[DAY]|[HOUR]|[MINUTE]|[SECOND]";
string datePath = legacy.WriteSource("live_date", dateSource);
await legacy.RenderView(datePath, null);
DateTime timeBefore = DateTime.Now;
string liveDate = await legacy.RenderView(datePath, null);
DateTime timeAfter = DateTime.Now;
string[] dateParts = liveDate.TrimEnd('\n').Split('|');
Func<DateTime, int>[] components = [time => time.Year, time => time.Month, time => time.Day,
    time => time.Hour, time => time.Minute, time => time.Second];
Equal(components.Length, dateParts.Length, "Число компонентов даты в Razor");
for (int index = 0; index < components.Length; index++)
{
    var component = components[index];
    if (dateParts[index] != component(timeBefore).ToString() && dateParts[index] != component(timeAfter).ToString())
        throw new InvalidOperationException($"Компонент времени Razor {index} не соответствует локальному времени.");
}
Equal("2026|12|28|4|5|6\n", Render(dateSource), "Шесть детерминированных подстановок времени");

const string chunksSource = "[Counter id=1]:[#parent]|[#parent]:[Counter id=1]|[#absent]|[#PARENT]";
const string parentSource = "([Counter id=1])[#child]([Counter id=1])";
const string childSource = "<em>[Page:Name]/[Counter id=1]</em>";
const string parentCall = "@{ Write(await Html.PartialAsync(\"/parent.cshtml\", Model, null)); }";
const string childCall = "@{ Write(await Html.PartialAsync(\"/child.cshtml\", Model, null)); }";
legacy.WriteSource("child", childSource);
legacy.WriteView("parent", "@model Page\n@{ int counter = 0; }(@(++counter))" + childCall + "(@(++counter))\n");
string legacyChunksPath = legacy.WriteView("chunks_root", "@model Page\n@{ int counter = 0; }@(++counter):" + parentCall + "|" + parentCall +
    ":@(++counter)|[#absent]|[#PARENT]\n");
var nested = ChunkSet(("parent", parentSource), ("child", childSource));
const string chunksExpected = "1:(1)<em>Сад/1</em>\n(2)\n|(1)<em>Сад/1</em>\n(2)\n:2|[#absent]|[#PARENT]\n";
Equal(chunksExpected, await legacy.RenderView(legacyChunksPath, product), "Эталон вложенных Razor partial");
Equal(chunksExpected, Render(chunksSource, product, nested), "Модель, область счётчиков и вложенные чанки");

var updated = ChunkSet(("parent", "новый"));
var onlyChunk = PublicTemplateParser.Parse("  [#parent]");
Equal("новый\n", RenderParsed(onlyChunk, product, updated), "Обновлённый снимок и пробелы вокруг известного чанка");
Equal("  [#parent]\n", RenderParsed(onlyChunk, product, noChunks), "Буквальный вывод неизвестного чанка с пробелами");
string onlyChunkPath = legacy.WriteView("standalone_chunk", "@model Page\n  " + parentCall + "\n");
Equal(await legacy.RenderView(onlyChunkPath, product), RenderParsed(onlyChunk, product, nested), "Эталон отдельного вызова чанка");
Equal(chunksExpected, Render(chunksSource, product, nested), "Предыдущий снимок сохранил прежние данные");

var counters = PublicTemplateParser.Parse("[Counter id=1][Product:IfSpecial][Counter id=1][/Product:IfSpecial][Counter id=1]");
Equal("123", RenderParsed(counters, product, noChunks), "Счётчик условия делит область шаблона");
Equal("12", RenderParsed(counters, regularPrice, noChunks), "Неисполненная ветвь не двигает счётчик");
const string counterInCondition = "[Product:IfSpecial([Counter id=2])]";
string legacyCounterInCondition = await legacy.RenderSource("legacy_counter_in_condition", counterInCondition, product);
if (!legacyCounterInCondition.Contains("counters.ContainsKey(2)", StringComparison.Ordinal))
    throw new InvalidOperationException("Прежний счётчик в условии должен выводить фрагмент преобразования текстом.");
Equal("1", Render(PublicTemplateParser.ConvertLegacyConditions(counterInCondition), product), "Счётчик внутри выполненного условия");
Equal("[Product:CurrentPrice]|[Product:CurrentPrice-Formatted]\n",
    Render("[Product:CurrentPrice]|[Product:CurrentPrice-Formatted]", ordinaryPage), "Цена вне модели товара");
await ExpectAsync<NullReferenceException>(() => legacy.RenderSource("legacy_missing_price", "[Product:CurrentPrice]", ordinaryPage),
    "Подтверждённое исключение прежней ветви цены");
await ExpectAsync<NullReferenceException>(() => legacy.RenderSource("legacy_missing_formatted_price", "[Product:CurrentPrice-Formatted]", null),
    "Подтверждённое исключение прежней форматированной цены без модели");

var shared = PublicTemplateParser.Parse(chunksSource);
Parallel.For(0, 256, _ => Equal(chunksExpected, RenderParsed(shared, product, nested), "Конкурентное исполнение одного дерева"));

foreach (string token in new[] { "[Product:Images{skip: 0}]", "<page-buttons>" })
    Equal(1, Expect<PublicTemplateException>(() => PublicTemplateParser.Parse("a" + token), "Неполная конструкция этапа 2").Offset, token);

foreach (string token in new[] { "[Counter id=]", "[Counter id=-1]", "[Counter id=2147483648]", "[Counter id=٣]", "[Counter id=1" })
    Equal(1, Expect<PublicTemplateException>(() => PublicTemplateParser.Parse("a" + token), "Повреждённый счётчик").Offset, token);

const string userChunk = "[Product:IfStock]\nсток\n[Product:IfStock]\n[Product:IfSpecial]\nспешл\n[Product:IfSpecial]\n" +
    "[Product:Description]\nАртикул: [Product:Article]";
var userProduct = new ProductPage { Content = "<p>Описание товара</p>", Article = "0007_ABC" };
Equal("[Product:IfStock]\nсток\n[Product:IfStock]\n[Product:IfSpecial]\nспешл\n[Product:IfSpecial]\n" +
    "<p>Описание товара</p>\nАртикул: 0007_ABC\n",
    Render("[#product_page_content]", userProduct, ChunkSet(("product_page_content", userChunk))),
    "Чанк product_page_content: подстановки после четырёх незакрытых условий");
Equal("abc[Product:IfSpecial]незакрыто Сад\n", Render("abc[Product:IfSpecial]незакрыто [Page:Name]", product),
    "Незакрытое условие не поглощает подстановку");
Equal("[Product:IfStfock] Сад! <em>Сад/1</em>\n",
    Render("[Product:IfStfock] [Product:Name]! [#child]", product, nested),
    "После опечатки в открывающем маркере выполняются подстановка и чанк");
Equal("[/Product:IfStfock] [Product:IfStock x]Сад! <em>Сад/1</em>\n",
    Render("[/Product:IfStfock] [Product:IfStock x][Page:Name]! [#child]", product, nested),
    "Маркеры с ошибками сохраняются, а подстановки и чанк после отдельной опечатки выполняются");
Expect<PublicTemplateException>(() => ChunkSet(("A", "[#A]")), "Самоссылка чанка");
var cycle = Expect<PublicTemplateException>(() => ChunkSet(("A", "[#B]"), ("B", "[Product:IfDiscount][#A][/Product:IfDiscount]")), "Косвенный цикл");
if (!cycle.Message.Contains('A') || !cycle.Message.Contains('B'))
    throw new InvalidOperationException("В диагностике цикла отсутствуют имена зависимостей.");
Expect<PublicTemplateException>(() => ChunkSet(("A", "один"), ("A", "два")), "Повторное имя чанка");
Equal("A\n/a\n/[#missing]\n", Render("[#A]/[#a]/[#missing]", null, ChunkSet(("A", "A"), ("a", "a"))),
    "Точное сравнение имён и текст неизвестной ссылки");

string deepConditions = string.Concat(Enumerable.Repeat("[Product:IfStock]", PublicTemplateParser.MaxConditionDepth + 1)) +
    "x" + string.Concat(Enumerable.Repeat("[/Product:IfStock]", PublicTemplateParser.MaxConditionDepth + 1));
Expect<PublicTemplateException>(() => PublicTemplateParser.Parse(deepConditions), "Слишком глубокие условия");
var deepChunks = Enumerable.Range(0, PublicTemplateSet.MaxChunkDepth + 1)
    .Select(i => ($"n{i}", i == PublicTemplateSet.MaxChunkDepth ? "x" : $"[#n{i + 1}]"))
    .ToArray();
Expect<PublicTemplateException>(() => ChunkSet(deepChunks), "Слишком глубокая ациклическая цепочка");
string conditionPrefix = string.Concat(Enumerable.Repeat("[Product:IfSpecial]", PublicTemplateParser.MaxConditionDepth));
string conditionSuffix = string.Concat(Enumerable.Repeat("[/Product:IfSpecial]", PublicTemplateParser.MaxConditionDepth));
var combinedDepth = ChunkSet(("one", conditionPrefix + "[#two]" + conditionSuffix),
    ("two", conditionPrefix + "x" + conditionSuffix));
Expect<PublicTemplateException>(() => Render("[#one]", product, combinedDepth), "Суммарная глубина условий и чанков");
var fanOut = ChunkSet(Enumerable.Range(0, 17).Select(i => ($"f{i}", i == 16 ? "x" : $"[#f{i + 1}][#f{i + 1}]")).ToArray());
Expect<PublicTemplateException>(() => Render("[#f0]", null, fanOut), "Слишком большое ациклическое разворачивание");
Expect<OperationCanceledException>(() => RenderParsed(shared, product, nested, new CancellationToken(true)), "Отмена рендера");

const string markup = "<script>const item = list[(1 + 2)]; fn((item));</script>\r\n" +
    "<style>.item { width: calc(100% - (2px)); }</style>\n";
const string condition = "[Product:IfSpecial]\r\n[Product:IfSpecial]<b>[#child]</b>[/Product:IfSpecial]" +
    markup + "[Product:IfDiscount]В наличии[/Product:IfDiscount]\t[/Product:IfSpecial]";
Equal("\r\n<b><em>Сад/1</em>\n</b>" + markup + "В наличии\t", Render(condition, product, nested),
    "Вложенные одинаковые и разные условия, чанки, CRLF, HTML, скрипт и CSS с круглыми скобками и )]");
Equal(condition + "\n", Render(condition, null), "Блок без модели товара");
var stockOnly = new ProductPage { Price = 100, OldPrice = 200 };
Equal("stock!\n", Render("[Product:IfDiscount]stock[/Product:IfDiscount][Product:IfSpecial]special[/Product:IfSpecial]!",
    stockOnly), "Условие Stock независимо от Special");
foreach (string malformed in new[]
{
    "[/Product:IfStock]", "[Product:IfSpecial][Product:IfStock]x[/Product:IfSpecial][/Product:IfStock]",
    "[Product:IfSpecial][Product:IfStock]x[/Product:IfSpecial][Page:Name][/Product:IfStock]",
    "[Product:IfSpecial]x[/Product:IfStock]", "[Product:IfStock x]", "[Product:IfStock(x)]",
    "[Product:IfStfock][Page:Name][/Product:IfStock]",
    "[Product:IfStock]<b>[Product:Name] [#child] [Counter id=-1]</b>[/Product:IfStfock]"
})
{
    Equal(malformed + "\n", Render(malformed, product, nested), "Повреждённое или старое условие выводится буквально");
    Equal(malformed + "good!\n", Render(malformed + "[Product:IfSpecial]good[/Product:IfSpecial]!", product, nested),
        "Корректный блок после ошибки выполняется");
}
Equal("[Product:IfStock]bad Садgood!\n",
    Render("[Product:IfStock]bad [Page:Name][Product:IfSpecial]good[/Product:IfSpecial]!", product),
    "Разбор продолжается после незакрытого блока");
Equal("[Product:IfSpecial(<b>старый маркер</b> <em>Сад/1</em>\n",
    Render("[Product:IfSpecial(<b>старый маркер</b> [#child]", product, nested),
    "Незакрытое старое условие не скрывает вызов чанка");
Expect<PublicTemplateException>(() => ChunkSet(("loop", "[Product:IfStock][#loop]")),
    "Цикл чанка обнаруживается после восстановления разбора");
Equal("ok[Product:IfStock]x[/Product:IfStfock] Сад!\n",
    Render("[Product:IfSpecial]ok[Product:IfStock]x[/Product:IfStfock] [Product:Name][/Product:IfSpecial]!", product),
    "Корректное внешнее условие выполняется, повреждённое вложенное остаётся текстом");
Equal("[Product:IfStock(bad [Page:Name][Product:IfSpecial]good[/Product:IfSpecial]!",
    PublicTemplateParser.ConvertLegacyConditions("[Product:IfStock(bad [Page:Name][Product:IfSpecial(good)]!"),
    "Преобразуется только корректное старое условие");

const string old = "a[Product:IfStock(\r\n[Product:IfStock((x))]\t)]b[Product:IfSpecial] y [/Product:IfSpecial]" +
    "<image alt=\"[Product:IfSpecial(q)]\" />[Product:Images{skip: 0}{left_side: [Product:IfStock(A)]}{right_side: [Product:IfSpecial(B)]}]";
const string converted = "a[Product:IfStock]\r\n[Product:IfStock](x)[/Product:IfStock]\t[/Product:IfStock]b" +
    "[Product:IfSpecial] y [/Product:IfSpecial]<image alt=\"[Product:IfSpecial]q[/Product:IfSpecial]\" />" +
    "[Product:Images{skip: 0}{left_side: [Product:IfStock]A[/Product:IfStock]}{right_side: [Product:IfSpecial]B[/Product:IfSpecial]}]";
Equal(converted, PublicTemplateParser.ConvertLegacyConditions(old), "Точная замена границ, в том числе в атрибуте и обеих частях галереи");
Equal(converted, PublicTemplateParser.ConvertLegacyConditions(converted), "Идемпотентность преобразования");
Equal("L[Product:IfStockLabel]R\n", Render("L[Product:IfStockLabel]R", product), "Посторонний маркер остаётся текстом");
Equal("[Product:IfStockLabel]Сад!\n", Render("[Product:IfSpecial][Product:IfStockLabel][Page:Name][/Product:IfSpecial]!", product),
    "Посторонний маркер не нарушает закрытие корректного условия");
Console.WriteLine("PASS: блочные условия и посимвольное преобразование.");

Console.WriteLine("PASS: дата и время, 2 эталона Razor partial, 3 подтверждённых расхождения, снимки, ошибки разбора, циклы, лимиты, отмена и 256 конкурентных рендеров.");
await Stage2Checks.RunAsync(legacy, args is ["--prior-binary", var priorBinaryPath] ? priorBinaryPath : null);

static PublicTemplateSet ChunkSet(params (string Name, string Source)[] chunks) => PublicTemplateSet.Create(
    chunks.Select(item => KeyValuePair.Create(item.Name, PublicTemplateParser.Parse(item.Source))));

static void Equal<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label}. Ожидалось {JsonSerializer.Serialize(expected)}, получено {JsonSerializer.Serialize(actual)}.");
}

static TException Expect<TException>(Action action, string label) where TException : Exception
{
    try { action(); }
    catch (TException error) { return error; }
    throw new InvalidOperationException($"{label}: ожидалось исключение {typeof(TException).Name}.");
}

static async Task ExpectAsync<TException>(Func<Task> action, string label) where TException : Exception
{
    try { await action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"{label}: ожидалось исключение {typeof(TException).Name}.");
}

internal sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}
