using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Treynessen.Database.Backup;

internal sealed class BackupJsonWriter(Stream destination, long sizeLimit) : IDisposable
{
    private static readonly byte[] Prefix = "{\"payload\":"u8.ToArray();
    private const string IntegrityPrefix = ",\"integrity\":{\"algorithm\":\"SHA-256\",\"value\":\"";
    private const string IntegritySuffix = "\"}}";
    private static readonly int FooterLength = 64 + IntegrityPrefix.Length + IntegritySuffix.Length;
    private const int ChunkSize = 4096;
    private const int FlushThreshold = 64 * 1024;

    private readonly ArrayBufferWriter<byte> buffer = new(FlushThreshold);
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly char[] textBuffer = new char[ChunkSize + 1];
    internal long BytesWritten { get; private set; }

    internal Utf8JsonWriter CreatePayloadWriter() => new(buffer);

    internal Task StartAsync(CancellationToken token) => WriteAsync(Prefix, token);

    internal async Task FlushPayloadAsync(Utf8JsonWriter json, CancellationToken token, bool finish = false)
    {
        if (!finish && buffer.WrittenCount + json.BytesPending < FlushThreshold) return;
        json.Flush();
        if (buffer.WrittenCount > sizeLimit - BytesWritten - FooterLength)
            throw new DatabaseBackupException(BackupFailure.SizeLimit);
        hash.AppendData(buffer.WrittenSpan);
        await WriteAsync(buffer.WrittenMemory, token);
        buffer.Clear();
    }

    internal async Task FinishAsync(Utf8JsonWriter json, CancellationToken token)
    {
        await FlushPayloadAsync(json, token, finish: true);
        string digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        await WriteAsync(Encoding.ASCII.GetBytes(IntegrityPrefix + digest + IntegritySuffix), token);
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length > sizeLimit - BytesWritten)
            throw new DatabaseBackupException(BackupFailure.SizeLimit);
        await destination.WriteAsync(bytes, token);
        BytesWritten += bytes.Length;
    }

    internal async Task WriteColumnAsync(Utf8JsonWriter json, BackupSchema.Column column, NpgsqlDataReader reader,
        int ordinal, CancellationToken token)
    {
        json.WritePropertyName(column.Name);
        if (await reader.IsDBNullAsync(ordinal, token))
        {
            if (column.Type is BackupSchema.Kind.LocalTime or BackupSchema.Kind.UtcTime)
                throw new DatabaseBackupException(BackupFailure.UnsupportedData);
            json.WriteNullValue();
            return;
        }

        switch (column.Type)
        {
            case BackupSchema.Kind.Integer:
                json.WriteNumberValue(await reader.GetFieldValueAsync<int>(ordinal, token));
                break;
            case BackupSchema.Kind.BigInt:
                json.WriteNumberValue(await reader.GetFieldValueAsync<long>(ordinal, token));
                break;
            case BackupSchema.Kind.Boolean:
                json.WriteBooleanValue(await reader.GetFieldValueAsync<bool>(ordinal, token));
                break;
            case BackupSchema.Kind.Text:
                using (var text = await reader.GetTextReaderAsync(ordinal, token))
                    await WriteTextAsync(json, text, token);
                break;
            case BackupSchema.Kind.LocalTime:
            case BackupSchema.Kind.UtcTime:
                json.WriteStringValue(FormatTime(await reader.GetFieldValueAsync<DateTime>(ordinal, token), column.Type == BackupSchema.Kind.UtcTime));
                break;
        }
    }

    private async Task WriteTextAsync(Utf8JsonWriter json, TextReader text, CancellationToken token)
    {
        int carry = 0;
        while (true)
        {
            int read = await text.ReadBlockAsync(textBuffer.AsMemory(carry, ChunkSize), token);
            int length = carry + read;
            bool final = read < ChunkSize;
            // [Комментарий ИИ-агента]: Пара суррогатов UTF-16 должна попасть в один сегмент JSON.
            carry = !final && char.IsHighSurrogate(textBuffer[length - 1]) ? 1 : 0;
            json.WriteStringValueSegment(textBuffer.AsSpan(0, length - carry), final);
            await FlushPayloadAsync(json, token);
            if (final) return;
            if (carry != 0) textBuffer[0] = textBuffer[length - 1];
        }
    }

    internal static string FormatTime(DateTime time, bool utc) =>
        time.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + (utc ? "Z" : "");

    public void Dispose()
    {
        Array.Clear(textBuffer);
        buffer.Clear();
        hash.Dispose();
    }
}
