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
    /// Optional observer invoked whenever a Blade template or Inertia page renders.
    /// Zero allocations when no handler is subscribed.
    /// </summary>
    public static event Action<ViewRendered>? Rendered;

    /// <summary>True when at least one view observer is subscribed.</summary>
    public static bool HasObservers => Rendered is not null;

    /// <summary>Notifies subscribed view observers.</summary>
    public static void NotifyRendered(string name, string? path = null, IReadOnlyList<string>? dataKeys = null)
    {
        if (Rendered is not { } handler)
            return;
        try
        {
            handler(new ViewRendered(name, path, dataKeys ?? []));
        }
        catch
        {
            // Observability must never break view rendering.
        }
    }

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
        if (Rendered is not null)
            NotifyRendered(view.ViewName ?? view.GetType().Name);
    }

    /// <summary>Renders <paramref name="view"/> to a string, for tests and e-mail bodies.</summary>
    public static string RenderToString(Template view)
    {
        var output = new ArrayBufferWriter<byte>();
        Render(view, output);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }
}
