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
    // The context of the render running on this thread, for the template helpers below. Rendering is synchronous
    // (sections and slots run inside the render that defines them), so a thread-static is exact; Execute restores
    // the previous value, so a view rendered from inside another render (RenderToString in a model) nests.
    [ThreadStatic]
    private static ViewContext? t_current;

    /// <summary>
    /// The view's dotted name (<c>pages.posts.index</c>), as Blade names it and <c>assertViewIs</c> checks it. Generated
    /// views return it; a hand-written template returns null.
    /// </summary>
    public virtual string? ViewName => null;

    /// <summary>M18: the context of the render running on this thread, for LaraNet.Mail's template helpers.</summary>
    internal static ViewContext? Current => t_current;

    /// <summary>Renders this template, and its layout if it has one, into <paramref name="context"/>.</summary>
    public void Execute(ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = t_current;
        t_current = context;
        // A component does not see the @error message of the template that calls it, as in Blade; its slots set
        // the caller's message again while they run (the generator captures it at the call).
        var component = this is ComponentTemplate;
        var callerError = context.ErrorMessage;
        if (component)
            context.ErrorMessage = null;
        try
        {
            ExecuteCore(context);
        }
        finally
        {
            t_current = previous;
            if (component)
                context.ErrorMessage = callerError;
        }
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
            Execute(context);
            context.Complete();
        }
        ViewRenderer.NotifyRendered(ViewName ?? GetType().Name);
        var flush = writer.FlushAsync(cancellationToken);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : flush.AsTask();
    }

    /// <summary>The generated template body.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected abstract void ExecuteCore(ViewContext context);

    // Template helpers, Laravel's names. They are members, not locals of the generated method, so a template local
    // with the same name (@foreach (var user in Model.Users)) shadows the helper instead of failing to compile.
#pragma warning disable IDE1006 // Laravel's lower-case helper names are the point.
    private static ViewEnvironment CurrentEnvironment
        => (t_current ?? throw new InvalidOperationException("Template helpers such as old() and route() work only while a template renders.")).Environment;

    /// <summary>
    /// <c>old("field")</c>: the value the user submitted before a failed validation redirected back, else
    /// <paramref name="fallback"/>.
    /// </summary>
    protected static string? old(string field, string? fallback = null) => CurrentEnvironment.Old(field, fallback);

    /// <summary><c>route("posts.edit", ("post", slug))</c>: the URL of a named route.</summary>
    protected static string route(string name, params (string Name, object? Value)[] values) => CurrentEnvironment.Route(name, values);

    /// <summary><c>session("status")</c>: a session value, such as a flash message.</summary>
    protected static string? session(string key) => CurrentEnvironment.Session(key);

    /// <summary><c>user&lt;Author&gt;()</c>: the signed-in user as <typeparamref name="TUser"/>, or null.</summary>
    protected static TUser? user<TUser>() where TUser : class => CurrentEnvironment.User as TUser;

    /// <summary>Inside <c>@error('field') ... @enderror</c>: the field's first error. Empty elsewhere.</summary>
    protected static string message => t_current?.ErrorMessage ?? string.Empty;

    // M14 · Localization: Laravel's translation helpers, in the locale of the request the view renders for.

    /// <summary><c>__("messages.welcome", ("name", Model.Name))</c>: the line in the request's locale. A literal key is checked at build time.</summary>
    protected static string __(string key, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.Get(key, replace);

    /// <summary>
    /// <c>{{ __html("messages.intro", ("name", Model.Name)) }}</c>: a line with trusted markup, written as HTML, with
    /// each replacement value HTML-encoded. Use it instead of <c>{!! __(...) !!}</c> whenever a replacement can hold
    /// input; <c>{!! !!}</c> writes the replacements raw, as Laravel does.
    /// </summary>
    protected static TranslatedHtml __html(string key, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.GetHtml(key, replace);

    /// <summary><c>trans("messages.welcome")</c>: the same as <c>__()</c>.</summary>
    protected static string trans(string key, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.Get(key, replace);

    /// <summary><c>trans_choice("messages.apples", count)</c>: the pluralized line, with <c>:count</c> replaced.</summary>
    protected static string trans_choice(string key, long number, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.Choice(key, number, replace);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static void __write_lang(ref HtmlWriter writer, string key, params ReadOnlySpan<(string Name, object? Value)> replace)
        => CurrentEnvironment.Lang.WriteGetTo(ref writer, key, replace);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static void __write_choice(ref HtmlWriter writer, string key, long number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => CurrentEnvironment.Lang.WriteChoiceTo(ref writer, key, number, replace);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static void __write_choice(ref HtmlWriter writer, string key, double number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => CurrentEnvironment.Lang.WriteChoiceTo(ref writer, key, number, replace);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static void __write_choice(ref HtmlWriter writer, string key, System.Collections.ICollection items, params ReadOnlySpan<(string Name, object? Value)> replace)
        => CurrentEnvironment.Lang.WriteChoiceTo(ref writer, key, items, replace);

    /// <inheritdoc cref="trans_choice(string, long, ReadOnlySpan{ValueTuple{string, object}})"/>
    protected static string trans_choice(string key, double number, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.Choice(key, number, replace);

    /// <inheritdoc cref="trans_choice(string, long, ReadOnlySpan{ValueTuple{string, object}})"/>
    protected static string trans_choice(string key, System.Collections.ICollection items, params ReadOnlySpan<(string Name, object? Value)> replace) => CurrentEnvironment.Lang.Choice(key, items, replace);

    /// <summary><c>lang</c>: the request's locale with Laravel's <c>Number</c> helpers and Carbon-style dates (<c>lang.Number.FileSize(n)</c>, <c>lang.Date(d).DiffForHumans()</c>).</summary>
    protected static Localization.Lang lang => CurrentEnvironment.Lang;
#pragma warning restore IDE1006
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
