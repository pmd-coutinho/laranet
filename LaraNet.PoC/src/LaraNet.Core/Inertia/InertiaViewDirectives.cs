using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using LaraNet.Core.Http;
using LaraNet.Core.Views;

namespace LaraNet.Core.Inertia;

/// <summary>
/// The runtime of the root view's <c>@inertia</c> and <c>@inertiaHead</c> directives (M11). They write what the view
/// environment gives for the page that <c>Inertia.Render</c> is rendering, and the SSR result when there is one.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class InertiaViewDirectives
{
    /// <summary>
    /// <c>@inertia</c>: the SSR body when the page was rendered on the server, otherwise
    /// <c>&lt;script data-page="app" type="application/json"&gt;{page}&lt;/script&gt;&lt;div id="app"&gt;&lt;/div&gt;</c>,
    /// as the Laravel adapter writes it.
    /// </summary>
    public static void WriteInertia(ViewContext context, string id)
    {
        var writer = context.Writer;
        if (writer.InAttributeValue)
            throw new InvalidOperationException("@inertia writes the page's <script> and root <div>, but this content is being written inside an attribute value (through @yield, @include, @parent or a slot placed in a quoted attribute). Put @inertia in the <body> text.");
        writer.WriteRaw(context.Environment.InertiaBody(id) ?? throw NotARootView("@inertia"));
    }

    /// <summary><c>@inertiaHead</c>: the SSR head elements (title, meta) when the page was rendered on the server, otherwise nothing.</summary>
    public static void WriteInertiaHead(ViewContext context)
    {
        var writer = context.Writer;
        if (writer.InAttributeValue)
            throw new InvalidOperationException("@inertiaHead writes elements, but this content is being written inside an attribute value. Put @inertiaHead in the <head> text.");
        writer.WriteRaw(context.Environment.InertiaHead() ?? throw NotARootView("@inertiaHead"));
    }

    /// <summary>The <c>@inertia</c> markup for the page this request renders, or null when it renders none.</summary>
    internal static string? Body(Request request, string id)
    {
        if (InertiaRequestState.Get(request) is not { Page: { } page } state)
            return null;
        if (state.Ssr is { } ssr)
            return ssr.Body;
        var encodedId = HtmlEncoder.Default.Encode(id);
        // Escaped for a script element by InertiaPage: no '<' and no '/' left unescaped, no HTML entities.
        return new StringBuilder(page.Utf8Json.Length + 96)
            .Append("<script data-page=\"").Append(encodedId).Append("\" type=\"application/json\">")
            .Append(page.ToScriptJson())
            .Append("</script><div id=\"").Append(encodedId).Append("\"></div>")
            .ToString();
    }

    /// <summary>The <c>@inertiaHead</c> markup for the page this request renders (empty without SSR), or null when it renders none.</summary>
    internal static string? Head(Request request)
        => InertiaRequestState.Get(request) is { Page: not null } state ? state.Ssr?.Head ?? string.Empty : null;

    private static InvalidOperationException NotARootView(string directive)
        => new($"{directive} is only valid in the Inertia root view, rendered by Inertia.Render for a first visit through the generated Render(request, model).");
}
