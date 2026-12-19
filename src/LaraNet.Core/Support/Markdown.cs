using System.Text;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LaraNet.Core.Support;

/// <summary>What <see cref="MarkdownOptions.HtmlInput"/> does with raw HTML in the Markdown.</summary>
public enum HtmlInputMode
{
    /// <summary>Raw HTML is removed (LaraNet's default; league/commonmark's <c>strip</c>).</summary>
    Strip,

    /// <summary>Raw HTML is written as text (<c>escape</c>).</summary>
    Escape,

    /// <summary>Raw HTML passes through (<c>allow</c>, Laravel's default). Only for Markdown you wrote yourself.</summary>
    Allow,
}

/// <summary>
/// Options for <see cref="Markdown"/>. The defaults are safe for text a user typed: raw HTML is stripped and unsafe link
/// targets (<c>javascript:</c>, <c>vbscript:</c>, <c>file:</c>, and <c>data:</c> except <c>data:image/png|gif|jpeg|webp</c> for images)
/// are emptied. Laravel's defaults allow both; set <see cref="HtmlInput"/> to <see cref="HtmlInputMode.Allow"/> and
/// <see cref="AllowUnsafeLinks"/> to opt in.
/// </summary>
public sealed record MarkdownOptions
{
    /// <summary>What to do with raw HTML. Default <see cref="HtmlInputMode.Strip"/>.</summary>
    public HtmlInputMode HtmlInput { get; init; } = HtmlInputMode.Strip;

    /// <summary>Whether <c>javascript:</c> and similar link targets are kept. Default false.</summary>
    public bool AllowUnsafeLinks { get; init; }

    /// <summary>Laravel's own defaults (<c>html_input: allow</c>, <c>allow_unsafe_links: true</c>): not safe for untrusted text.</summary>
    public static MarkdownOptions Laravel { get; } = new() { HtmlInput = HtmlInputMode.Allow, AllowUnsafeLinks = true };
}

/// <summary>
/// <c>Str::markdown</c> and <c>Str::inlineMarkdown</c>: CommonMark with GitHub-flavoured tables, strikethrough, bare-URL
/// autolinks and task lists, rendered by Markdig (AOT-clean, passes the CommonMark spec). League/commonmark, which
/// Laravel uses, is PHP-only; the two agree on the corpus in the conformance recording apart from the documented
/// differences.
/// </summary>
public static class Markdown
{
    private static readonly MarkdownPipeline Blocks = new MarkdownPipelineBuilder()
        .UsePipeTables().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).UseAutoLinks().UseTaskLists().Build();

    private static readonly MarkdownPipeline Inlines = BuildInlinePipeline();

    private static MarkdownPipeline BuildInlinePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough).UseAutoLinks();
        builder.BlockParsers.Clear();
        builder.BlockParsers.Add(new ParagraphBlockParser());
        return builder.Build();
    }

    /// <summary><c>Str::markdown</c>.</summary>
    public static string ToHtml(string markdown, MarkdownOptions? options = null) => Render(markdown, options ?? new MarkdownOptions(), Blocks, false);

    /// <summary><c>Str::inlineMarkdown</c>: only inline syntax (emphasis, code spans, links, images); block syntax stays text.</summary>
    public static string ToInlineHtml(string markdown, MarkdownOptions? options = null) => Render(markdown, options ?? new MarkdownOptions(), Inlines, true);

    private static string Render(string markdown, MarkdownOptions options, MarkdownPipeline pipeline, bool inline)
    {
        markdown = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var document = Markdig.Markdown.Parse(markdown, pipeline);
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer) { ImplicitParagraph = inline };
        pipeline.Setup(renderer);
        if (options.HtmlInput != HtmlInputMode.Allow)
        {
            ReplaceRenderer<HtmlBlockRenderer>(renderer, new SafeHtmlBlockRenderer(options.HtmlInput));
            ReplaceRenderer<HtmlInlineRenderer>(renderer, new SafeHtmlInlineRenderer(options.HtmlInput));
        }
        if (!options.AllowUnsafeLinks)
        {
            ReplaceRenderer<LinkInlineRenderer>(renderer, new SafeLinkInlineRenderer());
            ReplaceRenderer<AutolinkInlineRenderer>(renderer, new SafeAutolinkInlineRenderer());
        }
        renderer.Render(document);
        writer.Flush();
        var html = writer.ToString();
        return inline && html.Length > 0 && !html.EndsWith('\n') ? html + "\n" : html;
    }

    private static void ReplaceRenderer<TExisting>(HtmlRenderer renderer, IMarkdownObjectRenderer replacement)
        where TExisting : class, IMarkdownObjectRenderer
    {
        var index = -1;
        for (var i = 0; i < renderer.ObjectRenderers.Count; i++)
        {
            if (renderer.ObjectRenderers[i] is TExisting)
            {
                index = i;
                break;
            }
        }
        if (index >= 0)
            renderer.ObjectRenderers[index] = replacement;
        else
            renderer.ObjectRenderers.Add(replacement);
    }

    private sealed class SafeHtmlBlockRenderer(HtmlInputMode mode) : HtmlObjectRenderer<HtmlBlock>
    {
        protected override void Write(HtmlRenderer renderer, HtmlBlock obj)
        {
            if (mode == HtmlInputMode.Strip)
                return;
            var lines = obj.Lines;
            for (var i = 0; i < lines.Count; i++)
            {
                var slice = lines.Lines[i].Slice;
                if (slice.Text is null)
                    continue;
                renderer.WriteEscape(ref slice);
                renderer.WriteLine();
            }
        }
    }

    private sealed class SafeHtmlInlineRenderer(HtmlInputMode mode) : HtmlObjectRenderer<HtmlInline>
    {
        protected override void Write(HtmlRenderer renderer, HtmlInline obj)
        {
            if (mode == HtmlInputMode.Strip)
                return;
            renderer.WriteEscape(obj.Tag);
        }
    }

    private sealed class SafeLinkInlineRenderer : LinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            var url = link.GetDynamicUrl is not null ? link.GetDynamicUrl() ?? link.Url : link.Url;
            if (url is { Length: > 0 } && IsUnsafe(url, link.IsImage))
            {
                if (link.IsImage)
                {
                    var originalUrl = link.Url;
                    var originalDynamic = link.GetDynamicUrl;
                    try
                    {
                        link.Url = string.Empty;
                        link.GetDynamicUrl = null;
                        base.Write(renderer, link);
                    }
                    finally
                    {
                        link.Url = originalUrl;
                        link.GetDynamicUrl = originalDynamic;
                    }
                    return;
                }

                // Match league/commonmark's allow_unsafe_links => false: render <a>...</a> without an href attribute.
                if (renderer.EnableHtmlForInline)
                {
                    renderer.Write("<a");
                    renderer.WriteAttributes(link);
                    if (!string.IsNullOrEmpty(link.Title))
                    {
                        renderer.Write(" title=\"");
                        renderer.WriteEscape(link.Title);
                        renderer.Write('"');
                    }
                    renderer.Write('>');
                }
                renderer.WriteChildren(link);
                if (renderer.EnableHtmlForInline)
                    renderer.Write("</a>");
                return;
            }
            base.Write(renderer, link);
        }
    }

    private sealed class SafeAutolinkInlineRenderer : AutolinkInlineRenderer
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline obj)
        {
            var url = obj.IsEmail ? "mailto:" + obj.Url : obj.Url;
            if (url is { Length: > 0 } && IsUnsafe(url, isImage: false))
            {
                if (renderer.EnableHtmlForInline)
                {
                    renderer.Write("<a");
                    renderer.WriteAttributes(obj);
                    renderer.Write('>');
                }
                renderer.WriteEscape(obj.Url);
                if (renderer.EnableHtmlForInline)
                    renderer.Write("</a>");
                return;
            }
            base.Write(renderer, obj);
        }
    }

    // A browser ignores tabs, newlines and other control characters inside a scheme ("java\tscript:"), and attackers
    // also try HTML entities (decoded by Markdig) or percent-encoding ("java%73cript:", "%6aavascript:"). Normalize all
    // of those before checking the scheme.
    internal static bool IsUnsafe(string url, bool isImage)
    {
        var candidate = url;
        for (var pass = 0; pass < 3; pass++)
        {
            var decoded = DecodePercentEncoded(candidate);
            if (ReferenceEquals(decoded, candidate))
                break;
            candidate = decoded;
        }
        var builder = new StringBuilder(candidate.Length);
        foreach (var c in candidate)
        {
            if (c > ' ' && !char.IsControl(c) && !char.IsWhiteSpace(c))
                builder.Append(char.ToLowerInvariant(c));
        }
        var normalized = builder.ToString();
        if (normalized.StartsWith("javascript:", StringComparison.Ordinal) || normalized.StartsWith("vbscript:", StringComparison.Ordinal)
            || normalized.StartsWith("file:", StringComparison.Ordinal))
            return true;
        if (normalized.StartsWith("data:", StringComparison.Ordinal))
        {
            return !(isImage && IsAllowedDataImage(normalized));
        }
        return false;
    }

    private static string DecodePercentEncoded(string value)
    {
        if (!value.Contains('%', StringComparison.Ordinal))
            return value;
        var sb = new StringBuilder(value.Length);
        var changed = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length && TryHex(value[i + 1], out var hi) && TryHex(value[i + 2], out var lo))
            {
                sb.Append((char)((hi << 4) | lo));
                i += 2;
                changed = true;
            }
            else
            {
                sb.Append(value[i]);
            }
        }
        return changed ? sb.ToString() : value;
    }

    private static bool TryHex(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    private static bool IsAllowedDataImage(string normalized)
    {
        foreach (var prefix in AllowedDataImagePrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.Ordinal)
                && (normalized.Length == prefix.Length || normalized[prefix.Length] is ';' or ','))
                return true;
        }
        return false;
    }

    private static readonly string[] AllowedDataImagePrefixes =
        ["data:image/png", "data:image/gif", "data:image/jpeg", "data:image/webp"];
}
