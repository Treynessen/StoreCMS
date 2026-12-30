using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Treynessen.Security.Installation;
using Treynessen.Feeds;

namespace Treynessen.Database.Backup;

internal ref struct BackupValidationReader
{
    private readonly ReadOnlySpan<byte> bytes;
    private readonly BackupValidationReport report;
    private readonly CancellationToken token;
    private Utf8JsonReader json;

    private readonly List<int>[] ids = new List<int>[BackupValidationSchema.Tables.Length];
    private readonly List<int> deferredParents = [];
    private readonly HashSet<int> adminRoles = [];
    private readonly Dictionary<int, int> systemCandidates = [];
    private static readonly int[] VisitedTables = [
        BackupValidationSchema.TableIndex("UsualPages"),
        BackupValidationSchema.TableIndex("CategoryPages"),
        BackupValidationSchema.TableIndex("ProductPages")
    ];

    internal BackupValidationReader(ReadOnlySpan<byte> bytes, BackupValidationReport report, CancellationToken token)
    {
        this.bytes = bytes;
        this.report = report;
        this.token = token;
        json = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 8 });
    }

    internal void Read()
    {
        Next(JsonTokenType.StartObject);
        Property("payload");
        Next(JsonTokenType.StartObject);
        int start = Position;
        Property("format");
        ExpectText("storecms-db-backup", BackupValidationIssue.Format, "Неизвестный формат резервной копии.");
        Property("formatVersion");
        int version = ReadInt();
        report.FormatVersion = version;
        if (version is not (1 or BackupSchema.CurrentVersion)) Fail(BackupValidationIssue.Format, "Версия формата резервной копии не поддерживается.");
        report.Layout.FormatVersion = version;
        Property("engineVersion");
        Next(JsonTokenType.String);
        if (json.ValueSpan.IsEmpty) Fail(BackupValidationIssue.Value, "Отсутствует версия движка.");
        CheckText("engineVersion");
        ReadSchema(version == 1);
        int tableCount = version == 1 ? BackupSchema.LegacyTableCount : report.Layout.HasFeeds ? ids.Length : ids.Length - 1;
        Property("createdUtc");
        Next(JsonTokenType.String);
        report.CreatedUtc = ReadTime(utc: true, "createdUtc");

        Property("tables");
        Next(JsonTokenType.StartObject);
        for (int i = 0; i < tableCount; i++) ReadTable(i);
        Next(JsonTokenType.EndObject);

        Property("sequences");
        Next(JsonTokenType.StartObject);
        for (int i = 0; i < tableCount; i++)
        {
            var table = BackupValidationSchema.Tables[i].Projection;
            if (!table.HasSequence) continue;
            Property(table.Name);
            int next = ReadInt();
            var keys = ids[i];
            report.Layout.Next[table.Name] = next;
            if (next < 1 || (keys.Count > 0 && next <= keys[^1]))
                Fail(BackupValidationIssue.Sequence, $"Недопустимая нижняя граница последовательности {table.Name}.");
        }
        Next(JsonTokenType.EndObject);
        Next(JsonTokenType.EndObject);
        int end = checked((int)json.BytesConsumed);
        ReadIntegrity(bytes[start..end]);
    }

    private void ReadSchema(bool legacy)
    {
        Property("schema");
        Next(JsonTokenType.StartObject);
        Property("profile");
        Next(JsonTokenType.String);
        string profile = json.ValueTextEquals("E17"u8) ? "E17"
            : json.ValueTextEquals("E18"u8) ? "E18"
            : json.ValueTextEquals("E19"u8) ? "E19"
            : json.ValueTextEquals("E20"u8) ? "E20"
            : json.ValueTextEquals(BackupSchema.CurrentProfile) ? BackupSchema.CurrentProfile : null;
        if (profile == null || legacy != (profile == "E17"))
            Fail(BackupValidationIssue.Profile, "Профиль PostgreSQL не соответствует версии резервной копии.");
        report.Profile = profile;
        report.Layout.HasProductArticle = profile is "E19" or "E20" or BackupSchema.CurrentProfile;
        report.Layout.HasFeeds = profile is "E20" or BackupSchema.CurrentProfile;
        report.Layout.HasStock = profile == BackupSchema.CurrentProfile;
        Property("markerVersion");
        if (ReadInt() != 3) Fail(BackupValidationIssue.Profile, "Версия схемы установки должна быть 3.");
        Property("migrations");
        Next(JsonTokenType.StartArray);
        var migrations = profile switch
        {
            "E17" => BackupValidationSchema.LegacyMigrations,
            "E18" => BackupValidationSchema.PublicTemplateMigrations,
            "E19" => BackupValidationSchema.ProductArticleMigrations,
            "E20" => BackupValidationSchema.FeedMigrations,
            _ => BackupValidationSchema.Migrations
        };
        foreach (var (id, version) in migrations)
        {
            if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
                Fail(BackupValidationIssue.Migrations, "Неполная история миграций PostgreSQL.");
            Property("id");
            ExpectText(id, BackupValidationIssue.Migrations, "История миграций PostgreSQL не совпадает.");
            Property("version");
            ExpectText(version, BackupValidationIssue.Migrations, "Версия миграции PostgreSQL не совпадает.");
            Next(JsonTokenType.EndObject);
        }
        if (!json.Read() || json.TokenType != JsonTokenType.EndArray)
            Fail(BackupValidationIssue.Migrations, "В истории PostgreSQL присутствует лишняя миграция.");
        Next(JsonTokenType.EndObject);
    }

    private void ReadTable(int tableIndex)
    {
        var rules = BackupValidationSchema.Tables[tableIndex];
        var table = BackupSchema.ForProfile(rules.Projection, report.Layout.HasProductArticle, report.Layout.HasStock);
        rules = rules with { Projection = table };
        Property(table.Name);
        Next(JsonTokenType.StartObject);
        Property("rows");
        Next(JsonTokenType.StartArray);
        report.Layout.Rows[tableIndex] = checked((int)json.BytesConsumed);
        var keys = ids[tableIndex] = [];
        var unique = rules.UniqueTextColumns.Length > 0 ? new UniqueTextIndex() : null;
        Span<long?> values = stackalloc long?[table.Columns.Length];
        while (json.Read() && json.TokenType == JsonTokenType.StartObject)
        {
            token.ThrowIfCancellationRequested();
            ReadRow(rules, values);
            int id = (int)values[0].Value;
            if (keys.Count > 0 && id <= keys[^1])
                Fail(BackupValidationIssue.PrimaryKey, $"Таблица {table.Name}: ID повторяются или нарушен порядок возрастания.");
            keys.Add(id);
            if ((table.Name == "UserTypes" && keys.Count > PostgreSqlInstallationValidator.MaxInstallationRoles) ||
                (table.Name == "Users" && keys.Count > PostgreSqlInstallationValidator.MaxInstallationUsers))
                Fail(BackupValidationIssue.Installation, "Копия превышает допустимое число учётных записей или типов пользователей.");
            if (unique != null)
            {
                int[] columns = rules.UniqueTextColumns;
                var key = new TextKey((int)values[columns[0]].Value, columns.Length > 1 ? (int)values[columns[1]].Value : -1);
                CheckUnique(unique, key, table.Name);
            }

            foreach (var reference in rules.References)
            {
                if (values[reference.Column] is not long value) continue;
                if (reference.Table == tableIndex)
                {
                    if (keys.BinarySearch((int)value) < 0) deferredParents.Add((int)value);
                }
                else if (ids[reference.Table].BinarySearch((int)value) < 0)
                    Fail(BackupValidationIssue.ForeignKey, $"Таблица {table.Name}: отсутствует запись для {table.Columns[reference.Column].Name}.");
            }

            CheckDomain(table.Name, values);
        }
        if (json.TokenType != JsonTokenType.EndArray) Fail(BackupValidationIssue.Structure, $"Ожидался массив строк таблицы {table.Name}.");
        foreach (int parent in deferredParents)
        {
            token.ThrowIfCancellationRequested();
            if (keys.BinarySearch(parent) < 0)
                Fail(BackupValidationIssue.ForeignKey, $"Таблица {table.Name}: отсутствует указанная родительская запись.");
        }
        deferredParents.Clear();

        if (table.Name == "SecurityInstallation" && keys.Count != 1)
            Fail(BackupValidationIssue.Installation, "В SecurityInstallation требуется ровно одна системная запись.");
        Property("count");
        if (ReadInt() != keys.Count) Fail(BackupValidationIssue.Count, $"Счётчик строк таблицы {table.Name} не совпадает.");
        Next(JsonTokenType.EndObject);
        report.Counts.Add(table.Name, keys.Count);
        report.RowCount += keys.Count;
    }

    private void ReadRow(BackupValidationSchema.Table rules, scoped Span<long?> values)
    {
        var table = rules.Projection;
        uint seen = 0;
        int expected = 0;
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            CheckText("имя свойства строки");
            int index = expected < values.Length && json.ValueTextEquals(table.Columns[expected].Name) ? expected : -1;
            if (index < 0)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if (!json.ValueTextEquals(table.Columns[i].Name)) continue;
                    index = i;
                    break;
                }
            }
            if (index < 0 || (seen & (1u << index)) != 0)
                Fail(BackupValidationIssue.Structure, $"Таблица {table.Name}: неизвестное или повторяющееся поле.");
            seen |= 1u << index;
            expected++;
            if (!json.Read()) Fail(BackupValidationIssue.Json, "Строка таблицы оборвана.");
            string name = table.Columns[index].Name;
            if (json.TokenType == JsonTokenType.Null)
            {
                if (rules.Required[index])
                    Fail(BackupValidationIssue.Value, $"Таблица {table.Name}: поле {name} не допускает NULL.");
                values[index] = null;
                continue;
            }
            values[index] = ReadColumn(table.Columns[index]);
        }
        if (json.TokenType != JsonTokenType.EndObject || seen != (1u << values.Length) - 1)
            Fail(BackupValidationIssue.Structure, $"Таблица {table.Name}: неполный объект строки.");
    }

    private long ReadColumn(BackupSchema.Column column)
    {
        switch (column.Type)
        {
            case BackupSchema.Kind.Integer when json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int integer):
                return integer;
            case BackupSchema.Kind.BigInt when json.TokenType == JsonTokenType.Number && json.TryGetInt64(out long big):
                return big;
            case BackupSchema.Kind.Boolean when json.TokenType is JsonTokenType.True or JsonTokenType.False:
                return json.TokenType == JsonTokenType.True ? 1 : 0;
            case BackupSchema.Kind.Text when json.TokenType == JsonTokenType.String:
                CheckText(column.Name);
                return Position;
            case BackupSchema.Kind.LocalTime or BackupSchema.Kind.UtcTime when json.TokenType == JsonTokenType.String:
                return ReadTime(column.Type == BackupSchema.Kind.UtcTime, column.Name).Ticks;
            default:
                Fail(BackupValidationIssue.Value, $"Поле {column.Name}: значение несовместимо с типом PostgreSQL.");
                return 0;
        }
    }

    private void CheckDomain(string table, scoped ReadOnlySpan<long?> value)
    {
        // [Комментарий ИИ-агента]: Порядок значений задаёт общая проекция экспорта. Здесь проверяются прикладные ограничения E17.
        switch (table)
        {
            case "UserTypes":
                if (value[2] is < 1 or > 5 || !IsInstallationName((int)value[1].Value))
                    Fail(BackupValidationIssue.Installation, "Некорректное имя или уровень доступа типа пользователя.");
                if (value[2] == 5 && TextAt((int)value[1].Value).ValueTextEquals("Admin"u8))
                    adminRoles.Add((int)value[0].Value);
                break;
            case "Users":
                if (value[5] is < 10 or > 10080 || !IsInstallationName((int)value[1].Value))
                    Fail(BackupValidationIssue.Authentication, "Некорректный логин или время активности пользователя.");
                var password = TextAt((int)value[2].Value);
                if (password.ValueSpan.Length is < 84 or > 504 || !InstallationEvaluator.IsSupportedPasswordHash(password.GetString()))
                    Fail(BackupValidationIssue.Authentication, "Копия содержит неподдерживаемый формат сохранённого пароля.");
                if (adminRoles.Contains((int)value[6].Value))
                    systemCandidates.Add((int)value[0].Value, (int)value[6].Value);
                break;
            case "CategoryPages":
                CheckUInt32(value[1].Value, "ProductsCount");
                break;
            case BackupSchema.ProductsTable:
                CheckUInt32(value[1].Value, "Price");
                CheckUInt32(value[2].Value, "OldPrice");
                break;
            case "VisitedPages":
                if (value[3] is < 1 or > 3) Fail(BackupValidationIssue.Value, "VisitedPages: неизвестный тип страницы.");
                if (ids[VisitedTables[(int)value[3].Value - 1]].BinarySearch((int)value[2].Value) < 0)
                    report.MissingVisitedPages++;
                break;
            case "SecurityInstallation":
                if (value[0] != 0 || value[1] != 3 || value[3] != 1 ||
                    value[2] < new DateTime(2000, 1, 1).Ticks || value[2] > DateTime.UtcNow.AddMinutes(5).Ticks ||
                    value[4] is not long user || value[5] is not long role ||
                    !systemCandidates.TryGetValue((int)user, out int actualRole) || actualRole != role)
                    Fail(BackupValidationIssue.Installation, "Маркер E17 или связь системного пользователя с типом Admin некорректны.");
                report.Layout.Installation = new(new DateTime(value[2].Value, DateTimeKind.Utc),
                    (int)value[4].Value, (int)value[5].Value);
                break;
            case BackupSchema.FeedsTable:
                var name = TextAt((int)value[1].Value);
                var extension = TextAt((int)value[2].Value);
                if (name.ValueSpan.Length > FeedNames.NameLimit * 6 || extension.ValueSpan.Length > FeedNames.FileNameLimit * 6 ||
                    !FeedNames.IsFileName(name.GetString(), extension.GetString()))
                    Fail(BackupValidationIssue.Value, "Таблица Feeds: имя или расширение фида не соответствует правилам именования.");
                break;
            case BackupSchema.ProductBlockTable:
                if (value[0] != 0 || string.IsNullOrWhiteSpace(TextAt((int)value[1].Value).GetString()))
                    Fail(BackupValidationIssue.Value, "Некорректная запись товарного блока.");
                break;
        }
    }

    private void ReadIntegrity(ReadOnlySpan<byte> payload)
    {
        Property("integrity");
        Next(JsonTokenType.StartObject);
        Property("algorithm");
        ExpectText("SHA-256", BackupValidationIssue.Integrity, "Алгоритм контрольной суммы должен быть SHA-256.");
        Property("value");
        Next(JsonTokenType.String);
        var expected = json.ValueSpan;
        if (expected.Length != 64 || expected.IndexOfAnyExcept("0123456789abcdef"u8) >= 0)
            Fail(BackupValidationIssue.Integrity, "Контрольная сумма должна содержать 64 строчных шестнадцатеричных знака.");
        Next(JsonTokenType.EndObject);
        Next(JsonTokenType.EndObject);
        if (json.Read()) Fail(BackupValidationIssue.Structure, "После корневого объекта обнаружены дополнительные данные.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (!payload.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(1024 * 1024, payload.Length);
            hash.AppendData(payload[..length]);
            payload = payload[length..];
        }
        if (!expected.SequenceEqual(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(hash.GetHashAndReset()))))
        {
            report.Integrity = BackupIntegrity.Mismatch;
            Fail(BackupValidationIssue.Integrity, "Контрольная сумма исходного payload не совпадает.");
        }
        report.Integrity = BackupIntegrity.Verified;
    }

    private bool IsInstallationName(int position)
    {
        var text = new BackupJsonText(TextAt(position).ValueSpan);
        int length = 0;
        bool hasVisibleRune = false;
        while (text.MoveNext(out var rune))
        {
            if (++length > PostgreSqlInstallationValidator.MaxInstallationNameLength) return false;
            hasVisibleRune |= !Rune.IsWhiteSpace(rune);
        }
        return hasVisibleRune;
    }

    private void CheckUnique(UniqueTextIndex index, TextKey key, string table)
    {
        var hash = new HashCode();
        AddTextHash(ref hash, key.First);
        if (key.Second >= 0) AddTextHash(ref hash, key.Second);
        int code = hash.ToHashCode();
        if (index.Keys.TryAdd(code, key)) return;
        if (TextEquals(index.Keys[code], key)) Duplicate();
        if (!index.Collisions.TryGetValue(code, out var sameHash))
            index.Collisions.Add(code, sameHash = []);
        foreach (var other in sameHash)
            if (TextEquals(other, key)) Duplicate();
        sameHash.Add(key);

        void Duplicate() => Fail(BackupValidationIssue.UniqueKey, $"Таблица {table}: повторяется значение уникального индекса.");
    }

    private void AddTextHash(ref HashCode hash, int offset)
    {
        var text = new BackupJsonText(TextAt(offset).ValueSpan);
        int length = 0;
        while (text.MoveNext(out var rune))
        {
            if ((length++ & 4095) == 0) token.ThrowIfCancellationRequested();
            hash.Add(rune.Value);
        }
        hash.Add(length);
    }

    private bool TextEquals(TextKey first, TextKey second) =>
        TextEquals(first.First, second.First) && (first.Second < 0 || TextEquals(first.Second, second.Second));

    private bool TextEquals(int first, int second)
    {
        var left = TextAt(first);
        var right = TextAt(second);
        if (!left.ValueIsEscaped) return right.ValueTextEquals(left.ValueSpan);
        if (!right.ValueIsEscaped) return left.ValueTextEquals(right.ValueSpan);
        var a = new BackupJsonText(left.ValueSpan);
        var b = new BackupJsonText(right.ValueSpan);
        while (a.MoveNext(out var x))
            if (!b.MoveNext(out var y) || x != y) return false;
        return !b.MoveNext(out _);
    }

    private Utf8JsonReader TextAt(int offset)
    {
        var reader = new Utf8JsonReader(bytes[offset..]);
        reader.Read();
        return reader;
    }

    private void CheckText(string name)
    {
        if (!BackupJsonText.IsValid(json.ValueSpan, token))
            Fail(BackupValidationIssue.Value, $"Поле {name}: строка несовместима с PostgreSQL UTF-8.");
    }

    private DateTime ReadTime(bool utc, string name)
    {
        string format = utc ? "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'" : "yyyy-MM-dd'T'HH:mm:ss.ffffff";
        if (json.ValueSpan.Length <= 162 && BackupJsonText.IsValid(json.ValueSpan, token) &&
            DateTime.TryParseExact(json.GetString(), format, CultureInfo.InvariantCulture,
                utc ? DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal : DateTimeStyles.None, out var time))
            return time;
        Fail(BackupValidationIssue.Value, $"Поле {name}: недопустимая дата или точность времени.");
        return default;
    }

    private static void CheckUInt32(long value, string column)
    {
        if (value is < 0 or > uint.MaxValue)
            Fail(BackupValidationIssue.Value, $"Поле {column}: число находится вне диапазона UInt32.");
    }

    private int Position => checked((int)json.TokenStartIndex);

    private int ReadInt()
    {
        if (json.Read() && json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int value)) return value;
        Fail(BackupValidationIssue.Value, "Ожидалось целое число в диапазоне Int32.");
        return 0;
    }

    private void ExpectText(string text, BackupValidationIssue code, string message)
    {
        Next(JsonTokenType.String);
        if (!BackupJsonText.IsValid(json.ValueSpan, token) || !json.ValueTextEquals(text)) Fail(code, message);
    }

    private void Property(string name)
    {
        Next(JsonTokenType.PropertyName);
        if (!BackupJsonText.IsValid(json.ValueSpan, token) || !json.ValueTextEquals(name))
            Fail(BackupValidationIssue.Structure, $"Ожидалось свойство {name}. Проверьте состав и порядок свойств.");
    }

    private void Next(JsonTokenType type)
    {
        if (!json.Read() || json.TokenType != type)
            Fail(BackupValidationIssue.Structure, "Неожиданная структура JSON резервной копии.");
    }

    [DoesNotReturn]
    private static void Fail(BackupValidationIssue code, string message) => throw new BackupValidationException(code, message);

    private readonly record struct TextKey(int First, int Second);

    private sealed class UniqueTextIndex
    {
        internal readonly Dictionary<int, TextKey> Keys = [];
        internal readonly Dictionary<int, List<TextKey>> Collisions = [];
    }
}
