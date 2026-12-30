using System;
using System.Buffers;
using System.Text;
using System.Text.Unicode;
using System.Threading;

namespace Treynessen.Database.Backup;

internal ref struct BackupJsonText
{
    private ReadOnlySpan<byte> raw;

    internal BackupJsonText(ReadOnlySpan<byte> raw) => this.raw = raw;

    internal static bool IsValid(ReadOnlySpan<byte> raw, CancellationToken token)
    {
        if (!Utf8.IsValid(raw)) return false;
        while (true)
        {
            int escape = raw.IndexOf((byte)'\\');
            if (escape < 0) return true;
            token.ThrowIfCancellationRequested();
            raw = raw[escape..];
            if (!ReadEscape(ref raw, out _)) return false;
        }
    }

    internal bool MoveNext(out Rune value)
    {
        if (raw.IsEmpty)
        {
            value = default;
            return false;
        }
        if (raw[0] == '\\')
        {
            if (!ReadEscape(ref raw, out value))
                throw new InvalidOperationException("Ожидалась предварительно проверенная строка JSON.");
        }
        else
        {
            if (Rune.DecodeFromUtf8(raw, out value, out int used) != OperationStatus.Done)
                throw new InvalidOperationException("Ожидалась предварительно проверенная строка UTF-8.");
            raw = raw[used..];
        }
        return true;
    }

    private static bool ReadEscape(ref ReadOnlySpan<byte> raw, out Rune value)
    {
        byte escape = raw[1];
        raw = raw[2..];
        if (escape != 'u')
        {
            value = new Rune(escape switch
            {
                (byte)'b' => '\b', (byte)'f' => '\f', (byte)'n' => '\n',
                (byte)'r' => '\r', (byte)'t' => '\t', _ => (char)escape
            });
            return true;
        }

        char first = ReadCodeUnit(raw);
        raw = raw[4..];
        if (char.IsHighSurrogate(first) && raw.Length >= 6 && raw.StartsWith("\\u"u8))
        {
            char second = ReadCodeUnit(raw[2..]);
            raw = raw[6..];
            return Rune.TryCreate(first, second, out value);
        }
        value = default;
        return first != 0 && Rune.TryCreate(first, out value);
    }

    private static char ReadCodeUnit(ReadOnlySpan<byte> raw)
    {
        int code = 0;
        foreach (byte b in raw[..4])
            code = (code << 4) + (b <= '9' ? b - '0' : (b | 32) - 'a' + 10);
        return (char)code;
    }
}
