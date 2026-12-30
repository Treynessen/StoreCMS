using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace Treynessen.Database.Backup;

internal sealed record BackupInstallation(DateTime InitializedUtc, int SystemUserId, int SystemUserTypeId)
{
    internal bool Matches(DateTime initializedUtc, int? systemUserId, int? systemUserTypeId) =>
        InitializedUtc == initializedUtc && SystemUserId == systemUserId && SystemUserTypeId == systemUserTypeId;
}

internal sealed class BackupRestoreLayout
{
    internal int[] Rows { get; } = new int[BackupSchema.Tables.Count];
    internal int FormatVersion { get; set; }
    internal bool HasProductArticle { get; set; }
    internal bool HasFeeds { get; set; }
    internal bool HasStock { get; set; }
    internal Dictionary<string, int> Next { get; } = new(StringComparer.Ordinal);
    internal BackupInstallation Installation { get; set; }
}

internal sealed class BackupRestoreRows : IDisposable
{
    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private readonly BackupRestoreLayout layout;
    private readonly string legacyProductBlock;

    internal BackupRestoreRows(ValidatedDatabaseBackup file, string legacyProductBlock = null)
    {
        layout = file.Layout;
        this.legacyProductBlock = legacyProductBlock;
        map = file.MapRead();
        try { view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
        catch { map.Dispose(); throw; }
    }

    internal int Start(int table) => layout.Rows[table];

    internal unsafe object[] Read(BackupSchema.Table table, ref int offset)
    {
        if (!layout.HasFeeds && table.Name == BackupSchema.FeedsTable)
            return null;

        if (layout.FormatVersion == 1 && table.Name == BackupSchema.ProductBlockTable)
        {
            if (offset != 0 || legacyProductBlock == null) return null;
            offset = 1;
            return [0, legacyProductBlock];
        }
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        try
        {
            var bytes = new ReadOnlySpan<byte>(address + view.PointerOffset + offset, checked((int)view.Capacity) - offset);
            int start = 0;
            while (bytes[start] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)',') start++;
            if (bytes[start] == ']') return null;
            var row = new Utf8JsonReader(bytes[start..]);
            if (!row.Read() || row.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
            var fields = new object[table.Columns.Length];
            int storedCount = fields.Length;
            if (!layout.HasStock && table.Name == BackupSchema.ProductsTable)
            {
                fields[^1] = true;
                storedCount--;
                if (!layout.HasProductArticle)
                {
                    fields[^2] = DBNull.Value;
                    storedCount--;
                }
            }
            int ordinal = 0;
            while (row.Read() && row.TokenType == JsonTokenType.PropertyName)
            {
                int index = ordinal;
                if (index >= storedCount || !row.ValueTextEquals(table.Columns[index].Name))
                {
                    index = 0;
                    while (index < storedCount && !row.ValueTextEquals(table.Columns[index].Name)) index++;
                    if (index == storedCount) throw new InvalidDataException();
                }
                if (!row.Read()) throw new InvalidDataException();
                fields[index] = row.TokenType == JsonTokenType.Null ? DBNull.Value : ReadValue(ref row, table.Columns[index].Type);
                ordinal++;
            }
            if (row.TokenType != JsonTokenType.EndObject || ordinal != storedCount) throw new InvalidDataException();
            offset += checked(start + (int)row.BytesConsumed);
            return fields;
        }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }

    private static object ReadValue(ref Utf8JsonReader row, BackupSchema.Kind kind) => kind switch
    {
        BackupSchema.Kind.Integer => row.GetInt32(),
        BackupSchema.Kind.BigInt => row.GetInt64(),
        BackupSchema.Kind.Boolean => row.GetBoolean(),
        BackupSchema.Kind.Text => row.GetString(),
        BackupSchema.Kind.LocalTime or BackupSchema.Kind.UtcTime =>
            DateTime.ParseExact(row.GetString(), kind == BackupSchema.Kind.UtcTime
                ? "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'" : "yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture,
                kind == BackupSchema.Kind.UtcTime ? DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal : DateTimeStyles.None),
        _ => throw new InvalidDataException()
    };

    public void Dispose()
    {
        view.Dispose();
        map.Dispose();
    }
}
