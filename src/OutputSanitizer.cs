using System.Text;

namespace Vmlab;

// Strips terminal escape sequences, unsafe control characters, and Unicode BiDi overrides
// from untrusted guest text before it is printed to a host terminal or returned as plain text.
static class OutputSanitizer
{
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
