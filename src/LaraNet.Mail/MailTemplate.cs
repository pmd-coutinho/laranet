using System.Buffers;
using System.ComponentModel;
using System.Text;
using LaraNet.Core.Views;
using LaraNet.Mail.Rendering;

namespace LaraNet.Mail;

/// <summary>
/// A Markdown mail view: a template that uses <c>&lt;x-mail::...&gt;</c> components. The generator implements it on
/// such a view; <see cref="CreateTextView"/> returns the same view compiled with the text components, Laravel's
/// <c>renderText</c> of the same view.
/// </summary>
public interface IMarkdownMailView
{
    /// <summary>The text part of this mail, as a view with the same model.</summary>
    Template CreateTextView();
}

/// <summary>
/// The helpers LaraNet's mail component templates use where Laravel's call PHP functions and config:
/// <c>Markdown::parse($slot)</c>, <c>strip_tags</c>, <c>trim($slot)</c>, <c>config('app.name')</c> and
/// <c>date('Y')</c>. Slots are written as Blade writes them: rendered, then trimmed.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public static class MailTemplate
{
    [ThreadStatic]
    private static MailRenderState? t_state;

    /// <summary>The application's name (Laravel's <c>config('app.name')</c>), while a mail renders.</summary>
    public static string AppName => State.AppName;

    /// <summary>The application's URL (Laravel's <c>config('app.url')</c>), while a mail renders.</summary>
    public static string AppUrl => State.AppUrl;

    /// <summary>The current year (Laravel's <c>date('Y')</c>), from the mail renderer's clock.</summary>
    public static string Year => State.Year;

    /// <summary>The render's locale as an HTML <c>lang</c> value (<c>str_replace('_', '-', app()->getLocale())</c>).</summary>
    public static string HtmlLang => Template.Current?.Environment.Lang.HtmlLang ?? "en";

    /// <summary>
    /// <c>__($key)</c> in the render's locale. The mail components use it instead of <c>@lang</c> so the build does
    /// not require the application to define their lines (Laravel falls back to the key, and so does this).
    /// </summary>
    public static string Trans(string key, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Template.Current is { } context ? context.Environment.Lang.Get(key, replace) : key;

    /// <summary><c>{!! $slot !!}</c>: the slot's HTML, trimmed as Blade trims a slot.</summary>
    public static HtmlContent Html(Slot? slot) => new SlotTransform(slot, static text => text);

    /// <summary><c>Illuminate\Mail\Markdown::parse($slot)</c>.</summary>
    public static HtmlContent Markdown(Slot? slot) => new SlotTransform(slot, static text => MarkdownConverter.ToHtml(text));

    /// <summary><c>strip_tags($slot)</c>.</summary>
    public static HtmlContent StripTags(Slot? slot) => new SlotTransform(slot, static text => PhpStrings.StripTags(text));

    /// <summary><c>trim($slot)</c>: the slot's rendered text.</summary>
    public static string Text(Slot? slot) => slot is null ? string.Empty : Capture(slot);

    /// <summary>Whether a slot renders anything once trimmed (where Laravel's templates test <c>isset($slot)</c>).</summary>
    public static bool HasContent(Slot? slot) => slot is not null && Capture(slot).Length > 0;

    /// <summary>Renders a slot into a string with the writer of the running template, then trims it as PHP's <c>trim</c>.</summary>
    internal static string Capture(Slot slot)
    {
        var context = Template.Current ?? throw new InvalidOperationException("Mail template helpers work only while a template renders.");
        return Capture(slot, context.Writer);
    }

    private static string Capture(Slot slot, HtmlWriter writer)
    {
        var saved = writer.Target;
        var buffer = new ArrayBufferWriter<byte>();
        writer.Target = buffer;
        try
        {
            writer.Write(slot);
        }
        finally
        {
            writer.Target = saved;
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan).Trim(LibxmlHtmlWriter.PhpTrim);
    }

    private static MailRenderState State => t_state ?? MailRenderState.Default;

    /// <summary>Sets the values the mail components read for one render; dispose to restore the previous ones.</summary>
    internal static IDisposable Use(MailRenderState state)
    {
        var previous = t_state;
        t_state = state;
        return new Restore(previous);
    }

    private sealed class Restore(MailRenderState? previous) : IDisposable
    {
        public void Dispose() => t_state = previous;
    }

    /// <summary>Trusted HTML computed from a slot's rendered output when it is written.</summary>
    private sealed class SlotTransform(Slot? slot, Func<string, string> transform) : HtmlContent
    {
        internal override void WriteTo(HtmlWriter writer)
        {
            if (slot is null)
            {
                writer.WriteRaw(transform(string.Empty));
                return;
            }
            writer.WriteRaw(transform(Capture(slot, writer)));
        }
    }
}

/// <summary>The application values a mail render reads.</summary>
internal sealed record MailRenderState(string AppName, string AppUrl, string Year)
{
    public static MailRenderState Default { get; } = new("LaraNet", "http://localhost", DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
