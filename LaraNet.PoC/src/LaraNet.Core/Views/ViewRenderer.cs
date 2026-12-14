using System.Buffers;
using System.Text;
using LaraNet.Core.Http;

namespace LaraNet.Core.Views;

/// <summary>
/// Renders generated templates. A generated view also has a static <c>Render(model)</c> that calls
/// <see cref="ToResponse"/>.
/// </summary>
public static class ViewRenderer
{
    /// <summary>The content type of a rendered view.</summary>
    public const string HtmlContentType = "text/html; charset=utf-8";

    /// <summary>
    /// A response that renders <paramref name="view"/> into the response body's pipe when the kernel writes it,
    /// then flushes once. The view renders inside the request scope, after middleware has run. Nothing is sent
    /// until the render finishes, so an exception while rendering reaches Kestrel before any byte of the body: the
    /// client gets an empty 500, never a partial page. The view instance keeps no render state, so the response can
    /// be cached and written many times.
    /// </summary>
    public static Response ToResponse(Template view, int statusCode = 200)
    {
        ArgumentNullException.ThrowIfNull(view);
        return Response.Custom(statusCode, HtmlContentType, view.WriteToAsync);
    }

    /// <summary>Renders <paramref name="view"/> into <paramref name="output"/>.</summary>
    public static void Render(Template view, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(view);
        using var context = new ViewContext(output);
        view.Execute(context);
        context.Complete();
    }

    /// <summary>Renders <paramref name="view"/> to a string, for tests and e-mail bodies.</summary>
    public static string RenderToString(Template view)
    {
        var output = new ArrayBufferWriter<byte>();
        Render(view, output);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }
}
