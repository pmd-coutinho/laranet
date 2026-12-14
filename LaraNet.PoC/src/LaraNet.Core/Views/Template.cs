using System.ComponentModel;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Views;

/// <summary>
/// The base of every class the source generator emits for a <c>.blade.html</c> template. A view derives from
/// <see cref="ViewTemplate{TModel}"/>, a component (a template under <c>Views/components/</c>) from
/// <see cref="ComponentTemplate"/>.
/// </summary>
/// <remarks>
/// A template instance holds only its model or props: all render state lives in the <see cref="ViewContext"/> and
/// in locals of the generated method. One instance, or a cached <c>Response</c> built from it, can be rendered
/// many times and by several threads at once.
/// </remarks>
public abstract class Template
{
    /// <summary>Renders this template, and its layout if it has one, into <paramref name="context"/>.</summary>
    public void Execute(ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ExecuteCore(context);
    }

    /// <summary>
    /// Renders the template to the response body. Rendering is synchronous, into the response's
    /// <c>PipeWriter</c>, and the body is flushed once at the end: nothing is sent before the whole page has
    /// rendered. If the template throws, no byte has reached the client, so Kestrel answers with an empty 500.
    /// </summary>
    public Task WriteToAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        var writer = response.BodyWriter;
        using (var context = new ViewContext(writer))
        {
            ExecuteCore(context);
            context.Complete();
        }
        var flush = writer.FlushAsync(cancellationToken);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : flush.AsTask();
    }

    /// <summary>The generated template body.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected abstract void ExecuteCore(ViewContext context);
}

/// <summary>A view: a template with a typed model, declared with <c>@model(Type)</c>.</summary>
public abstract class ViewTemplate<TModel> : Template
{
    /// <summary>Creates the view for one render.</summary>
    protected ViewTemplate(TModel model) => Model = model;

    /// <summary>The model the view renders.</summary>
    public TModel Model { get; }
}

/// <summary>
/// A component, used as <c>&lt;x-name&gt;</c>. Its props, declared with <c>@props(...)</c>, are generated
/// properties; every other attribute is in <see cref="Attributes"/>.
/// </summary>
public abstract class ComponentTemplate : Template
{
    /// <summary>The attributes the caller passed that are not props.</summary>
    public AttributeBag Attributes { get; init; } = AttributeBag.Empty;

    /// <summary>The default slot: the content between the component's tags.</summary>
    public Slot Slot { get; init; } = Slot.Empty;
}
