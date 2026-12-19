using System.Text;

namespace LaraNet.Core.Support;

/// <summary>PHP's <c>wordwrap</c> (ext/standard/string.c), on UTF-8 bytes as PHP counts them.</summary>
internal static class PhpWordwrap
{
    public static string Wrap(string text, int width, string breakText, bool cut)
    {
        if (text.Length == 0)
            return text;
        if (breakText.Length == 0)
            throw new ArgumentException("Argument #3 ($break) cannot be empty", nameof(breakText));
        if (width == 0 && cut)
            throw new ArgumentException("Argument #4 ($cut_long_words) cannot be true when argument #2 ($width) is 0", nameof(cut));
        var bytes = Encoding.UTF8.GetBytes(text);
        var brk = Encoding.UTF8.GetBytes(breakText);
        var length = bytes.Length;
        var result = new List<byte>(length + 16);
        int lastStart = 0, lastSpace = 0, current;
        if (brk.Length == 1 && !cut)
        {
            var copy = (byte[])bytes.Clone();
            for (current = 0; current < length; current++)
            {
                if (copy[current] == brk[0])
                    lastStart = lastSpace = current + 1;
                else if (copy[current] == ' ')
                {
                    if (current - lastStart >= width)
                    {
                        copy[current] = brk[0];
                        lastStart = current + 1;
                    }
                    lastSpace = current;
                }
                else if (current - lastStart >= width && lastStart != lastSpace)
                {
                    copy[lastSpace] = brk[0];
                    lastStart = lastSpace + 1;
                }
            }
            return Encoding.UTF8.GetString(copy);
        }
        for (current = 0; current < length; current++)
        {
            if (bytes[current] == brk[0] && current + brk.Length < length && bytes.AsSpan(current, brk.Length).SequenceEqual(brk))
            {
                result.AddRange(bytes.AsSpan(lastStart, current - lastStart + brk.Length).ToArray());
                current += brk.Length - 1;
                lastStart = lastSpace = current + 1;
            }
            else if (bytes[current] == ' ')
            {
                if (current - lastStart >= width)
                {
                    result.AddRange(bytes.AsSpan(lastStart, current - lastStart).ToArray());
                    result.AddRange(brk);
                    lastStart = current + 1;
                }
                lastSpace = current;
            }
            else if (current - lastStart >= width && cut && lastStart >= lastSpace)
            {
                result.AddRange(bytes.AsSpan(lastStart, current - lastStart).ToArray());
                result.AddRange(brk);
                lastStart = lastSpace = current;
            }
            else if (current - lastStart >= width && lastStart < lastSpace)
            {
                result.AddRange(bytes.AsSpan(lastStart, lastSpace - lastStart).ToArray());
                result.AddRange(brk);
                lastStart = lastSpace = lastSpace + 1;
            }
        }
        if (lastStart != current)
            result.AddRange(bytes.AsSpan(lastStart, current - lastStart).ToArray());
        return Encoding.UTF8.GetString([.. result]);
    }
}
