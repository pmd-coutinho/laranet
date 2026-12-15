using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LaraNet.Mail.Rendering;

/// <summary>
/// Laravel's <c>Markdown::parse</c>: league/commonmark with the CommonMark core and the GFM table extension, and
/// <c>allow_unsafe_links</c> off. Markdig parses (it passes the CommonMark spec); the renderers below write what
/// league writes where Markdig's own differ: table alignment as <c>align="..."</c>, URLs encoded as league's
/// <c>UrlEncoder</c> encodes them, and unsafe link targets dropped.
/// </summary>
internal static partial class MarkdownConverter
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables(new PipeTableOptions { RequireHeaderSeparator = true, UseHeaderForColumnCount = true })
        .Build();

    public static string ToHtml(string markdown)
    {
        var document = Markdown.Parse(SplitTableCodeSpans(markdown), Pipeline);
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<LinkInlineRenderer>(new LeagueLinkRenderer());
        renderer.ObjectRenderers.Replace<AutolinkInlineRenderer>(new LeagueAutolinkRenderer());
        renderer.ObjectRenderers.Replace<HtmlTableRenderer>(new LeagueTableRenderer());
        renderer.ObjectRenderers.Replace<ListRenderer>(new LeagueListRenderer());
        renderer.Render(document);
        writer.Flush();
        return writer.ToString();
    }

    /// <summary>
    /// league's <c>ImageRenderer::getAltText</c>: the literal text of every node under the image (text, code, inline
    /// HTML as written, entities decoded), newlines for line breaks.
    /// </summary>
    private static string AltText(ContainerInline container)
    {
        var builder = new StringBuilder();
        Append(container);
        return builder.ToString();

        void Append(ContainerInline parent)
        {
            foreach (var inline in parent)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        builder.Append(literal.Content.ToString());
                        break;
                    case CodeInline code:
                        builder.Append(code.Content);
                        break;
                    case HtmlInline html:
                        builder.Append(html.Tag);
                        break;
                    case HtmlEntityInline entity:
                        builder.Append(entity.Transcoded.ToString());
                        break;
                    case LineBreakInline:
                        builder.Append('\n');
                        break;
                    case ContainerInline child:
                        Append(child);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// GFM splits a table row into cells before it parses inlines, so a pipe inside backticks still ends a cell
    /// (league does this; Markdig parses the code span first). In the rows of each pipe table, a backtick run that
    /// has no closing run inside its own cell is escaped, which gives the cell the literal backtick GFM gives it.
    /// </summary>
    internal static string SplitTableCodeSpans(string markdown)
    {
        if (!markdown.Contains('`') || !markdown.Contains('|'))
            return markdown;
        var lines = markdown.Split('\n');
        var inFence = false;
        var inTable = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart(' ');
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                inTable = false;
                continue;
            }
            if (inFence || line.Length - trimmed.Length >= 4)
            {
                inTable = false;
                continue;
            }
            if (line.Trim().Length == 0)
            {
                inTable = false;
                continue;
            }
            if (!inTable && line.Contains('|') && i + 1 < lines.Length && DelimiterRow().IsMatch(lines[i + 1]))
                inTable = true;
            if (inTable && line.Contains('`'))
                lines[i] = EscapeUnclosedBackticks(line);
        }
        return string.Join('\n', lines);
    }

    private static string EscapeUnclosedBackticks(string row)
    {
        var cells = new List<string>();
        var start = 0;
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i] == '\\')
            {
                i++;
                continue;
            }
            if (row[i] == '|')
            {
                cells.Add(row[start..i]);
                start = i + 1;
            }
        }
        cells.Add(row[start..]);
        return string.Join('|', cells.Select(EscapeCell));

        static string EscapeCell(string cell)
        {
            var builder = new StringBuilder(cell.Length + 4);
            var i = 0;
            while (i < cell.Length)
            {
                if (cell[i] == '\\' && i + 1 < cell.Length)
                {
                    builder.Append(cell, i, 2);
                    i += 2;
                    continue;
                }
                if (cell[i] != '`')
                {
                    builder.Append(cell[i++]);
                    continue;
                }
                var run = 1;
                while (i + run < cell.Length && cell[i + run] == '`')
                    run++;
                var close = FindRun(cell, i + run, run);
                if (close >= 0)
                {
                    builder.Append(cell, i, close + run - i);
                    i = close + run;
                    continue;
                }
                for (var k = 0; k < run; k++)
                    builder.Append("\\`");
                i += run;
            }
            return builder.ToString();
        }

        static int FindRun(string text, int from, int length)
        {
            for (var i = from; i < text.Length; i++)
            {
                if (text[i] != '`')
                    continue;
                var run = 1;
                while (i + run < text.Length && text[i + run] == '`')
                    run++;
                if (run == length)
                    return i;
                i += run - 1;
            }
            return -1;
        }
    }

    [GeneratedRegex(@"^ {0,3}\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DelimiterRow();

    /// <summary>RegexHelper::isLinkPotentiallyUnsafe.</summary>
    internal static bool IsUnsafe(string url)
    {
        url = url.Replace("\t", string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty).TrimStart(ControlAndSpace);
        return UnsafeProtocol().IsMatch(url) && !SafeDataProtocol().IsMatch(url);
    }

    private static readonly char[] ControlAndSpace = Enumerable.Range(0, 0x21).Select(static i => (char)i).ToArray();

    private static readonly string[] EncodeCache =
    [
        "%00", "%01", "%02", "%03", "%04", "%05", "%06", "%07", "%08", "%09", "%0A", "%0B", "%0C", "%0D", "%0E", "%0F",
        "%10", "%11", "%12", "%13", "%14", "%15", "%16", "%17", "%18", "%19", "%1A", "%1B", "%1C", "%1D", "%1E", "%1F",
        "%20", "!", "%22", "#", "$", "%25", "&", "'", "(", ")", "*", "+", ",", "-", ".", "/",
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", ":", ";", "%3C", "=", "%3E", "?",
        "@", "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O",
        "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z", "%5B", "%5C", "%5D", "%5E", "_",
        "%60", "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m", "n", "o",
        "p", "q", "r", "s", "t", "u", "v", "w", "x", "y", "z", "%7B", "%7C", "%7D", "~", "%7F",
    ];

    /// <summary>league's <c>UrlEncoder::unescapeAndEncode</c> (Markdig has already removed backslash escapes).</summary>
    internal static string EncodeUrl(string uri)
    {
        var builder = new StringBuilder(uri.Length + 8);
        for (var i = 0; i < uri.Length; i++)
        {
            var c = uri[i];
            if (c == '%' && i + 2 < uri.Length && char.IsAsciiHexDigit(uri[i + 1]) && char.IsAsciiHexDigit(uri[i + 2]))
            {
                builder.Append('%').Append(uri[i + 1]).Append(uri[i + 2]);
                i += 2;
                continue;
            }
            if (c < 128)
            {
                builder.Append(EncodeCache[c]);
                continue;
            }
            var length = char.IsHighSurrogate(c) && i + 1 < uri.Length ? 2 : 1;
            foreach (var b in Encoding.UTF8.GetBytes(uri.Substring(i, length)))
                builder.Append('%').Append(((int)b).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            i += length - 1;
        }
        return builder.ToString();
    }

    /// <summary>league's <c>Xml::escape</c>.</summary>
    internal static string Escape(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    [GeneratedRegex("^(?:javascript|vbscript|file|data):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeProtocol();

    [GeneratedRegex("^data:image/(?:png|gif|jpeg|webp)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeDataProtocol();

    private sealed class LeagueLinkRenderer : HtmlObjectRenderer<LinkInline>
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            var url = EncodeUrl(link.GetDynamicUrl?.Invoke() ?? link.Url ?? string.Empty);
            if (link.IsImage)
            {
                renderer.Write("<img src=\"").Write(IsUnsafe(url) ? string.Empty : Escape(url)).Write("\" alt=\"");
                renderer.Write(Escape(AltText(link))).Write('"');
                if (link.Title is not null)
                    renderer.Write(" title=\"").Write(Escape(link.Title)).Write('"');
                renderer.Write(" />");
                return;
            }
            renderer.Write("<a");
            if (!IsUnsafe(url))
                renderer.Write(" href=\"").Write(Escape(url)).Write('"');
            if (link.Title is not null)
                renderer.Write(" title=\"").Write(Escape(link.Title)).Write('"');
            renderer.Write('>');
            renderer.WriteChildren(link);
            renderer.Write("</a>");
        }
    }

    private sealed class LeagueAutolinkRenderer : HtmlObjectRenderer<AutolinkInline>
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline link)
        {
            var url = (link.IsEmail ? "mailto:" : string.Empty) + EncodeUrl(link.Url);
            renderer.Write("<a");
            if (!IsUnsafe(url))
                renderer.Write(" href=\"").Write(Escape(url)).Write('"');
            renderer.Write('>').Write(Escape(link.Url)).Write("</a>");
        }
    }

    /// <summary>
    /// league's <c>ListBlockRenderer</c> and <c>ListItemRenderer</c>: an item's content starting with a tag goes on
    /// a new line, and one ending with a tag is followed by one.
    /// </summary>
    private sealed class LeagueListRenderer : HtmlObjectRenderer<ListBlock>
    {
        protected override void Write(HtmlRenderer renderer, ListBlock list)
        {
            renderer.EnsureLine();
            if (list.IsOrdered)
            {
                renderer.Write("<ol");
                if (list.OrderedStart is { } start && start != "1")
                    renderer.Write(" start=\"").Write(int.Parse(start, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture)).Write('"');
                renderer.Write(">\n");
            }
            else
            {
                renderer.Write("<ul>\n");
            }
            foreach (var item in list)
            {
                var listItem = (ListItemBlock)item;
                var previousWriter = renderer.Writer;
                var previousImplicit = renderer.ImplicitParagraph;
                using var capture = new StringWriter();
                renderer.Writer = capture;
                renderer.ImplicitParagraph = !list.IsLoose;
                renderer.WriteChildren(listItem);
                renderer.ImplicitParagraph = previousImplicit;
                renderer.Writer = previousWriter;
                var contents = capture.ToString().TrimEnd('\n');
                if (contents.StartsWith('<'))
                    contents = "\n" + contents;
                if (contents.EndsWith('>'))
                    contents += "\n";
                renderer.Write("<li>").Write(contents).Write("</li>\n");
            }
            renderer.Write(list.IsOrdered ? "</ol>" : "</ul>").WriteLine();
        }
    }

    /// <summary>league's <c>TableRenderer</c>, <c>TableSectionRenderer</c>, <c>TableRowRenderer</c> and <c>TableCellRenderer</c>.</summary>
    private sealed class LeagueTableRenderer : HtmlObjectRenderer<Table>
    {
        protected override void Write(HtmlRenderer renderer, Table table)
        {
            renderer.EnsureLine();
            renderer.Write("<table>\n");
            var header = table.OfType<TableRow>().Where(static r => r.IsHeader).ToList();
            var body = table.OfType<TableRow>().Where(static r => !r.IsHeader).ToList();
            if (header.Count > 0)
            {
                renderer.Write("<thead>\n");
                foreach (var row in header)
                    WriteRow(renderer, table, row, "th");
                renderer.Write("</thead>\n");
            }
            if (body.Count > 0)
            {
                renderer.Write("<tbody>\n");
                foreach (var row in body)
                    WriteRow(renderer, table, row, "td");
                renderer.Write("</tbody>\n");
            }
            renderer.Write("</table>").WriteLine();
        }

        private static void WriteRow(HtmlRenderer renderer, Table table, TableRow row, string tag)
        {
            renderer.Write("<tr>\n");
            var columns = table.OfType<TableRow>().FirstOrDefault()?.Count ?? row.Count;
            for (var i = 0; i < columns; i++)
            {
                var alignment = i < table.ColumnDefinitions.Count ? table.ColumnDefinitions[i].Alignment : null;
                renderer.Write('<').Write(tag);
                if (alignment is { } align)
                {
                    renderer.Write(" align=\"").Write(align switch
                    {
                        TableColumnAlign.Left => "left",
                        TableColumnAlign.Center => "center",
                        _ => "right",
                    }).Write('"');
                }
                renderer.Write('>');
                if (i < row.Count && row[i] is TableCell cell)
                {
                    var previous = renderer.ImplicitParagraph;
                    renderer.ImplicitParagraph = true;
                    renderer.WriteChildren(cell);
                    renderer.ImplicitParagraph = previous;
                }
                renderer.Write("</").Write(tag).Write(">\n");
            }
            renderer.Write("</tr>\n");
        }
    }
}
