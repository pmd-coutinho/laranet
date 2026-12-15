using System.Buffers;
using System.Text;
using LaraNet.Core.Views;

namespace LaraNet.Core.Localization;

/// <summary>
/// Renders a view without a request in a chosen locale, for e-mail bodies and tests: the template's <c>__()</c>,
/// <c>trans_choice()</c>, <c>@lang</c>, <c>@choice</c> and <c>lang</c> use the given <see cref="Lang"/>. Helpers that need a
/// request (<c>@csrf</c>, <c>route()</c>, <c>@vite</c>) throw, as with <see cref="ViewRenderer.RenderToString"/>.
/// </summary>
public static class LocalizedViews
{
    /// <summary>Renders <paramref name="view"/> into <paramref name="output"/> in the locale of <paramref name="lang"/>.</summary>
    public static void Render(Template view, IBufferWriter<byte> output, Lang lang)
    {
        ArgumentNullException.ThrowIfNull(view);
        using var context = new ViewContext(output, new LangEnvironment(lang));
        view.Execute(context);
        context.Complete();
    }

    /// <summary>Renders <paramref name="view"/> to a string in the locale of <paramref name="lang"/>.</summary>
    public static string RenderToString(Template view, Lang lang)
    {
        var output = new ArrayBufferWriter<byte>();
        Render(view, output, lang);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    /// <summary>Renders <paramref name="view"/> to a string in <paramref name="locale"/> with <paramref name="translator"/>'s lines.</summary>
    public static string RenderToString(Template view, Translator translator, string locale)
    {
        ArgumentNullException.ThrowIfNull(translator);
        Translator.ValidateLocale(locale);
        return RenderToString(view, new Lang(translator, locale, null));
    }

    private sealed class LangEnvironment(Lang lang) : ViewEnvironment
    {
        private const string NeedsRequest = "needs the request: render the view with request.View(...) or the generated Render(request, ...).";

        public override Lang Lang => lang;
        public override string CsrfToken => throw new InvalidOperationException("@csrf " + NeedsRequest);
        public override string? Old(string field, string? fallback) => fallback;
        public override string? Error(string field) => null;
        public override string? Session(string key) => null;
        public override object? User => null;
        public override bool Can<TResource>(string ability, TResource resource) => false;
        public override string Route(string name, (string Name, object? Value)[] values) => throw new InvalidOperationException("route() " + NeedsRequest);
        public override string ViteTags(string[] entries) => throw new InvalidOperationException("@vite " + NeedsRequest);
    }
}
