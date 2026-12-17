using System.Runtime.InteropServices;
using System.Text;

namespace Vmlab;

// Strips terminal escape sequences, unsafe control characters, and Unicode BiDi overrides
// from untrusted guest text before it is printed to a host terminal or returned as plain text.
static partial class OutputSanitizer
{
    const int StdOutputHandle = -11;
    const int StdErrorHandle = -12;

    static volatile bool _directConsoleDisabled;
    static TextWriter? _initialConsoleOut;
    static TextWriter? _initialConsoleError;

    internal static void InitConsoleWriters(TextWriter consoleOut, TextWriter consoleError)
    {
        _initialConsoleOut = consoleOut;
        _initialConsoleError = consoleError;
    }

    internal static void DisableDirectConsole() => _directConsoleDisabled = true;

    public static void WriteSafe(TextWriter writer, string text)
    {
        var sanitized = Sanitize(text);
        if (sanitized.Length == 0)
            return;
        if (TryWriteConsole(writer, sanitized))
            return;
        writer.Write(SanitizeForEncoding(sanitized, writer.Encoding));
        writer.Flush();
    }

    public static void WriteLineSafe(TextWriter writer, string text)
    {
        var sanitized = Sanitize(text);
        if (TryWriteConsole(writer, sanitized + Environment.NewLine))
            return;
        writer.WriteLine(SanitizeForEncoding(sanitized, writer.Encoding));
        writer.Flush();
    }

    internal static string SanitizeSingleLine(string text) =>
        Sanitize(text).ReplaceLineEndings(" ");

    // Prevents non-Unicode Windows OEM code pages (such as CP437/CP850) from narrowing printable
    // Unicode characters (like U+2190 -> 0x1B ESC or U+2022 -> 0x07 BEL) into terminal control bytes.
    public static string SanitizeForEncoding(string text, Encoding encoding)
    {
        if (string.IsNullOrEmpty(text) || IsUnicodeEncoding(encoding))
            return text;

        StringBuilder? sb = null;
        int n = text.Length;
        int i = 0;
        while (i < n)
        {
            char c = text[i];
            if (c < 0x80)
            {
                sb?.Append(c);
                i++;
                continue;
            }

            int len = char.IsHighSurrogate(c) && i + 1 < n && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            if (ProducesControlByte(encoding, text.AsSpan(i, len)))
            {
                if (sb is null)
                {
                    sb = new StringBuilder(n);
                    if (i > 0) sb.Append(text, 0, i);
                }
                sb.Append('?');
            }
            else
            {
                sb?.Append(text, i, len);
            }
            i += len;
        }

        return sb is null ? text : sb.ToString();
    }

    static bool IsUnicodeEncoding(Encoding encoding) =>
        encoding.CodePage is 65001 or 1200 or 1201 or 12000 or 12001;

    static bool ProducesControlByte(Encoding encoding, ReadOnlySpan<char> chars)
    {
        int max = encoding.GetMaxByteCount(chars.Length);
        Span<byte> stackBuf = stackalloc byte[32];
        Span<byte> buf = max <= stackBuf.Length ? stackBuf : new byte[max];
        int written;
        try { written = encoding.GetBytes(chars, buf); }
        catch (EncoderFallbackException) { return false; }

        for (int j = 0; j < written; j++)
        {
            byte b = buf[j];
            if (b < 0x20 || b == 0x7f)
                return true;
        }
        return false;
    }

    static bool TryWriteConsole(TextWriter writer, string text)
    {
        if (_directConsoleDisabled)
            return false;

        int stdHandleId;
        if (ReferenceEquals(writer, Console.Out) && ReferenceEquals(writer, _initialConsoleOut) && !Console.IsOutputRedirected)
            stdHandleId = StdOutputHandle;
        else if (ReferenceEquals(writer, Console.Error) && ReferenceEquals(writer, _initialConsoleError) && !Console.IsErrorRedirected)
            stdHandleId = StdErrorHandle;
        else
            return false;

        var handle = GetStdHandle(stdHandleId);
        if (handle == 0 || handle == -1 || !GetConsoleMode(handle, out _))
            return false;

        writer.Flush();
        return WriteConsoleChunked(handle, text);
    }

    static unsafe bool WriteConsoleChunked(nint handle, string text)
    {
        fixed (char* ptr = text)
        {
            int offset = 0;
            int total = text.Length;
            while (offset < total)
            {
                int chunk = Math.Min(16384, total - offset);
                if (offset + chunk < total && char.IsHighSurrogate(text[offset + chunk - 1]))
                    chunk--;
                if (!WriteConsoleW(handle, ptr + offset, (uint)chunk, out uint written, 0) || written == 0)
                    return offset > 0;
                offset += (int)written;
            }
        }
        return true;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WriteConsoleW(nint hConsoleOutput, char* lpBuffer, uint nNumberOfCharsToWrite, out uint lpNumberOfCharsWritten, nint lpReserved);

    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        int first = FindFirstUnsafe(text);
        if (first < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        if (first > 0)
            sb.Append(text, 0, first);

        int i = first;
        int n = text.Length;
        while (i < n)
        {
            char c = text[i];

            if (c == '\x1b')
            {
                i = SkipEsc(text, i + 1);
                continue;
            }

            if (c is >= '\x80' and <= '\x9f')
            {
                i = SkipC1(text, c, i + 1);
                continue;
            }

            if (c == '\r')
            {
                if (i + 1 < n && text[i + 1] == '\n')
                {
                    sb.Append("\r\n");
                    i += 2;
                }
                else
                {
                    i++;
                }
                continue;
            }

            if (IsUnsafeControl(c) || IsBidiControl(c))
            {
                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    static int FindFirstUnsafe(string text)
    {
        int n = text.Length;
        for (int i = 0; i < n; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 >= n || text[i + 1] != '\n')
                    return i;
                continue;
            }

            if (IsUnsafeControl(c) || IsBidiControl(c))
                return i;
        }
        return -1;
    }

    static bool IsUnsafeControl(char c) =>
        (c < 0x20 && c is not ('\t' or '\n' or '\r'))
        || c == 0x7f
        || c is >= '\x80' and <= '\x9f';

    static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F'
        or (>= '\u202A' and <= '\u202E')
        or (>= '\u2066' and <= '\u2069');

    static int SkipEsc(string text, int i)
    {
        int n = text.Length;
        if (i >= n)
            return n;

        return text[i] switch
        {
            '[' => SkipCsi(text, i + 1),
            ']' => SkipOsc(text, i + 1),
            'P' or 'X' or '^' or '_' => SkipStringSequence(text, i + 1),
            _ => SkipOtherEsc(text, i),
        };
    }

    static int SkipC1(string text, char c1, int i) => c1 switch
    {
        '\x9b' => SkipCsi(text, i),
        '\x9d' => SkipOsc(text, i),
        '\x90' or '\x98' or '\x9e' or '\x9f' => SkipStringSequence(text, i),
        _ => i,
    };

    // ECMA-48 CSI: parameter bytes (0x30..0x3F), intermediate bytes (0x20..0x2F), final byte (0x40..0x7E).
    static int SkipCsi(string text, int i)
    {
        int n = text.Length;
        while (i < n && text[i] is >= '\x30' and <= '\x3f') i++;
        while (i < n && text[i] is >= '\x20' and <= '\x2f') i++;
        if (i < n && text[i] is >= '\x40' and <= '\x7e') i++;
        return i;
    }

    // OSC terminates at BEL (0x07), 7-bit ST (ESC \), 8-bit ST (0x9C), or end of string.
    static int SkipOsc(string text, int i)
    {
        int n = text.Length;
        while (i < n)
        {
            char c = text[i++];
            if (c is '\x07' or '\x9c')
                return i;
            if (c == '\x1b' && i < n && text[i] == '\\')
                return i + 1;
        }
        return n;
    }

    // DCS, SOS, PM, and APC terminate at 7-bit ST (ESC \), 8-bit ST (0x9C), or end of string.
    static int SkipStringSequence(string text, int i)
    {
        int n = text.Length;
        while (i < n)
        {
            char c = text[i++];
            if (c == '\x9c')
                return i;
            if (c == '\x1b' && i < n && text[i] == '\\')
                return i + 1;
        }
        return n;
    }

    // Other ESC sequences: optional intermediate bytes (0x20..0x2F) followed by one final byte (0x30..0x7E).
    static int SkipOtherEsc(string text, int i)
    {
        int n = text.Length;
        while (i < n && text[i] is >= '\x20' and <= '\x2f') i++;
        if (i < n && text[i] is >= '\x30' and <= '\x7e') i++;
        return i;
    }
}
