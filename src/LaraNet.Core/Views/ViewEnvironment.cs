namespace LaraNet.Core.Views;

/// <summary>
/// What a view reads from the request it renders for: the CSRF token (<c>@csrf</c>), old input (<c>old()</c>),
/// validation errors (<c>@error</c>), session values (<c>session()</c>), the signed-in user (<c>@auth</c>,
/// <c>@guest</c>, <c>@can</c>), named routes (<c>route()</c>) and Vite assets (<c>@vite</c>).
/// </summary>
/// <remarks>
/// <c>request.View(...)</c> renders with <c>WebViewEnvironment</c>, which reads M9's session, user, URL generator
/// and Vite manifest. A view rendered without a request (<see cref="ViewRenderer.RenderToString"/>, an e-mail body)
/// gets <see cref="None"/>: no user, no old input or errors, and <c>@csrf</c>, <c>route()</c> and <c>@vite</c>
/// throw. Tests can derive their own.
/// </remarks>
public abstract class ViewEnvironment
{
    /// <summary>The environment of a view rendered without a request.</summary>
    public static ViewEnvironment None { get; } = new NoRequestEnvironment();

    /// <summary>The session's CSRF token, for <c>@csrf</c>.</summary>
    public abstract string CsrfToken { get; }

    /// <summary>The value flashed for <paramref name="field"/> by the last failed form, else <paramref name="fallback"/>.</summary>
    public abstract string? Old(string field, string? fallback);

    /// <summary>The first validation error for <paramref name="field"/>, or null.</summary>
    public abstract string? Error(string field);

    /// <summary>A session value, such as a flashed <c>status</c>, or null.</summary>
    public abstract string? Session(string key);

    /// <summary>The signed-in user, or null.</summary>
    public abstract object? User { get; }

    /// <summary>True when a user is signed in.</summary>
    public bool IsAuthenticated => User is not null;

    /// <summary>True when the signed-in user passes the policy for <paramref name="ability"/> on <paramref name="resource"/>.</summary>
    public abstract bool Can<TResource>(string ability, TResource resource);

    /// <summary>M24: <c>@can('ability')</c> without a resource: the gate's ability for the signed-in user (or a guest).</summary>
    public virtual bool Can(string ability) => false;

    /// <summary>The path of a named route.</summary>
    public abstract string Route(string name, (string Name, object? Value)[] values);

    /// <summary>The script and stylesheet tags for Vite entry points.</summary>
    public abstract string ViteTags(string[] entries);

    /// <summary>
    /// M14: the translator in the request's locale, for <c>__()</c>, <c>trans_choice()</c>, <c>@lang</c>, <c>@choice</c>
    /// and <c>lang</c>. Without a request: the framework's English lines.
    /// </summary>
    public virtual Localization.Lang Lang => default;

    /// <summary>
    /// M11: the markup of <c>@inertia</c> (the page's script and root element, or the SSR body) for the page being
    /// rendered, or null when this is not an Inertia root view.
    /// </summary>
    public virtual string? InertiaBody(string id) => null;

    /// <summary>M11: the markup of <c>@inertiaHead</c> (the SSR head), empty without SSR, or null when this is not an Inertia root view.</summary>
    public virtual string? InertiaHead() => null;

    private sealed class NoRequestEnvironment : ViewEnvironment
{
    private const string NeedsRequest = "needs the request: render the view with request.View(...) or the generated Render(request, ...).";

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
