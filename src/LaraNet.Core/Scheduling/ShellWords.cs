using System.Text;

namespace LaraNet.Core.Scheduling;

/// <summary>
/// Splits a command line as a POSIX shell does: whitespace separates words; <c>'...'</c> is literal; inside <c>"..."</c> a
/// backslash escapes only <c>$</c>, <c>`</c>, <c>"</c>, <c>\</c> and a newline; outside quotes a backslash escapes the next
/// character. Laravel hands a scheduled command line to the shell, so <c>'it'\''s'</c> (how a quote is escaped in a
/// parameter) must give <c>it's</c>. No expansion is done: variables, globs and operators stay as written.
/// </summary>
internal static class ShellWords
{
    public static List<string> Split(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var words = new List<string>();
        var current = new StringBuilder();
        var inWord = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            switch (c)
            {
                case ' ' or '\t' or '\n':
                    if (inWord)
                    {
                        words.Add(current.ToString());
                        current.Clear();
                        inWord = false;
                    }
                    break;
                case '\'':
                    inWord = true;
                    var close = commandLine.IndexOf('\'', i + 1);
                    if (close < 0)
                        throw new FormatException("Unterminated single quote in the command line.");
                    current.Append(commandLine, i + 1, close - i - 1);
                    i = close;
                    break;
                case '"':
                    inWord = true;
                    i++;
                    while (true)
                    {
                        if (i >= commandLine.Length)
                            throw new FormatException("Unterminated double quote in the command line.");
                        var d = commandLine[i];
                        if (d == '"')
                            break;
                        if (d == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '$' or '`' or '"' or '\\' or '\n')
                        {
                            i++;
                            if (commandLine[i] != '\n')
                                current.Append(commandLine[i]);
                        }
                        else
                        {
                            current.Append(d);
                        }
                        i++;
                    }
                    break;
                case '\\':
                    if (i + 1 < commandLine.Length && commandLine[i + 1] == '\n')
                    {
                        i++;
                        break; // a line continuation joins the lines; it neither starts nor ends a word
                    }
                    // An escaped character; a trailing backslash stays literal, as sh -c reads it.
                    current.Append(i + 1 < commandLine.Length ? commandLine[++i] : '\\');
                    inWord = true;
                    break;
                default:
                    inWord = true;
                    current.Append(c);
                    break;
            }
        }
        if (inWord)
            words.Add(current.ToString());
        return words;
    }
}
