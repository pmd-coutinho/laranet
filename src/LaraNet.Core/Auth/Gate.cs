using LaraNet.Core.Events;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// A policy's <c>before</c> method (Laravel's <c>Policy::before($user, $ability)</c>): implement it on an
/// <see cref="IResourcePolicy{TUser, TResource}"/> to answer before the policy runs. Null lets the policy decide.
/// </summary>
public interface IPolicyBefore<in TUser>
{
    /// <summary>An answer for every ability of the policy, or null to let the policy decide.</summary>
    PolicyResult? Before(TUser user, string ability);
}

/// <summary>Laravel's <c>Illuminate\Auth\Access\Events\GateEvaluated</c>: dispatched after every gate check, when listened to.</summary>
public sealed class GateEvaluated(object? user, string ability, PolicyResult? result, IReadOnlyList<object?> arguments)
{
    /// <summary>The user checked, or null for a guest.</summary>
    public object? User { get; } = user;

    /// <summary>The ability.</summary>
    public string Ability { get; } = ability;

    /// <summary>The raw result: null when nothing answered.</summary>
    public PolicyResult? Result { get; } = result;

    /// <summary>The arguments passed.</summary>
    public IReadOnlyList<object?> Arguments { get; } = arguments;
}

/// <summary>The arguments of a gate check: none, one or two, kept without an array.</summary>
public readonly struct GateArguments
{
    internal GateArguments(int count, object? first, object? second)
    {
        Count = count;
        First = first;
        Second = second;
    }

    /// <summary>How many arguments were passed.</summary>
    public int Count { get; }

    /// <summary>The first argument (Laravel's <c>$arguments[0]</c>), or null.</summary>
    public object? First { get; }

    /// <summary>The second argument, or null.</summary>
    public object? Second { get; }

    internal object?[] ToArray() => Count switch { 0 => [], 1 => [First], _ => [First, Second] };
}

/// <summary>
/// Laravel's <c>Gate</c>: abilities defined with closures, <c>before</c> and <c>after</c> hooks, and the policies of
/// M4, behind one check. Register it with <c>services.AddGate&lt;TUser&gt;(gate =&gt; ...)</c>; check with
/// <c>request.Gate()</c>. <c>[Can]</c>, the <c>Can</c> route middleware, <c>@can</c> and form request
/// <c>Authorize</c> all run through it, so a <c>Before</c> hook applies to policies too.
/// </summary>
public abstract class Gate
{
    private protected Gate()
    {
    }

    /// <summary>The user type the gate's callbacks take.</summary>
    public abstract Type UserType { get; }

    /// <summary>Laravel's <c>Gate::has</c>: every ability is defined.</summary>
    public abstract bool Has(params string[] abilities);

    /// <summary>Laravel's <c>Gate::inspect($ability)</c> for <paramref name="user"/> (null for a guest).</summary>
    public abstract PolicyResult Inspect(IServiceProvider services, object? user, string ability);

    /// <summary>Laravel's <c>Gate::inspect($ability, $argument)</c>: the argument's policy answers when one is registered.</summary>
    public abstract PolicyResult Inspect<T>(IServiceProvider services, object? user, string ability, T argument);

    /// <summary>Laravel's <c>Gate::inspect($ability, [$first, $second])</c>.</summary>
    public abstract PolicyResult Inspect<T1, T2>(IServiceProvider services, object? user, string ability, T1 first, T2 second);

    /// <summary>
    /// Laravel's <c>Gate::inspect($ability, Model::class)</c>: an ability without a model, answered by
    /// <see cref="IResourcePolicy{TUser, TResource}"/>'s <c>Authorize(user, ability)</c> overload, or else a defined ability.
    /// </summary>
    public abstract PolicyResult InspectFor<TResource>(IServiceProvider services, object? user, string ability);

    /// <summary>
    /// A policy check from <c>[Can]</c>, the <c>Can</c> route middleware, <c>@can</c> or <see cref="IAuthorizer"/>: the
    /// before hooks, <paramref name="policy"/>, then the after hooks. A user of another type than the gate's goes to the
    /// policy alone.
    /// </summary>
    internal abstract PolicyResult InspectPolicy<TPolicyUser, TResource>(IServiceProvider services, TPolicyUser user, string ability,
        TResource resource, IResourcePolicy<TPolicyUser, TResource> policy);
}

/// <summary>The gate for an application whose users are <typeparamref name="TUser"/>.</summary>
public sealed class Gate<TUser> : Gate where TUser : class
{
    private readonly Dictionary<string, Ability> _abilities = new(StringComparer.Ordinal);
    private Hook[] _before = [];
    private AfterHook[] _after = [];
    private PolicyResult? _defaultDenial;

    private sealed record Ability(Func<TUser?, GateArguments, PolicyResult?> Invoke, bool AllowsGuests);

    private sealed record Hook(Func<TUser?, string, GateArguments, PolicyResult?> Invoke, bool AllowsGuests);

    private sealed record AfterHook(Func<TUser?, string, PolicyResult?, GateArguments, PolicyResult?> Invoke, bool AllowsGuests);

    /// <inheritdoc/>
    public override Type UserType => typeof(TUser);

    /// <summary>True when a before or after hook is registered: the checks of <c>[Can]</c> then go through the gate.</summary>
    internal bool HasHooks => _before.Length > 0 || _after.Length > 0;

    // ---------------------------------------------------------------- defining

    /// <summary>Laravel's <c>Gate::define</c> for an ability without arguments. A guest is denied without calling it.</summary>
    public Gate<TUser> Define(string ability, Func<TUser, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(ability, (user, _) => callback(user!), allowsGuests: false);
    }

    /// <summary>Laravel's <c>Gate::define</c> with one argument (<c>fn (User $user, Post $post)</c>).</summary>
    public Gate<TUser> Define<TArgument>(string ability, Func<TUser, TArgument, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(ability, (user, args) => callback(user!, Argument<TArgument>(ability, args, 0)), allowsGuests: false);
    }

    /// <summary>Laravel's <c>Gate::define</c> with two arguments.</summary>
    public Gate<TUser> Define<TFirst, TSecond>(string ability, Func<TUser, TFirst, TSecond, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(ability, (user, args) => callback(user!, Argument<TFirst>(ability, args, 0), Argument<TSecond>(ability, args, 1)), allowsGuests: false);
    }

    /// <summary>Laravel's <c>Gate::define('ability', fn (?User $user) =&gt; ...)</c>: called for guests too, with null.</summary>
    public Gate<TUser> DefineAllowingGuests(string ability, Func<TUser?, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(ability, (user, _) => callback(user), allowsGuests: true);
    }

    /// <summary><c>DefineAllowingGuests</c> with one argument.</summary>
    public Gate<TUser> DefineAllowingGuests<TArgument>(string ability, Func<TUser?, TArgument, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(ability, (user, args) => callback(user, Argument<TArgument>(ability, args, 0)), allowsGuests: true);
    }

    private Gate<TUser> Add(string ability, Func<TUser?, GateArguments, PolicyResult?> invoke, bool allowsGuests)
    {
        ArgumentException.ThrowIfNullOrEmpty(ability);
        _abilities[ability] = new Ability(invoke, allowsGuests);
        return this;
    }

    /// <summary>
    /// Laravel's <c>Gate::before</c>: runs before every check, policies included. The first non-null answer is final
    /// (an administrator bypass returns <c>true</c> for an administrator and null otherwise). Not called for guests.
    /// </summary>
    public Gate<TUser> Before(Func<TUser, string, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _before = [.. _before, new Hook((user, ability, _) => callback(user!, ability), false)];
        return this;
    }

    /// <summary><see cref="Before(Func{TUser, string, PolicyResult?})"/> with the check's arguments.</summary>
    public Gate<TUser> Before(Func<TUser, string, GateArguments, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _before = [.. _before, new Hook((user, ability, args) => callback(user!, ability, args), false)];
        return this;
    }

    /// <summary>A <c>before</c> hook called for guests too (Laravel's <c>fn (?User $user, ...)</c>).</summary>
    public Gate<TUser> BeforeAllowingGuests(Func<TUser?, string, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _before = [.. _before, new Hook((user, ability, _) => callback(user, ability), true)];
        return this;
    }

    /// <summary>
    /// Laravel's <c>Gate::after</c>: runs after every check with its result. It can only answer a check that had no
    /// answer yet (<c>$result ??= $afterResult</c>); a result that is already true or false stays. Not called for guests.
    /// </summary>
    public Gate<TUser> After(Func<TUser, string, PolicyResult?, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _after = [.. _after, new AfterHook((user, ability, result, _) => callback(user!, ability, result), false)];
        return this;
    }

    /// <summary>An <c>after</c> hook called for guests too.</summary>
    public Gate<TUser> AfterAllowingGuests(Func<TUser?, string, PolicyResult?, PolicyResult?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _after = [.. _after, new AfterHook((user, ability, result, _) => callback(user, ability, result), true)];
        return this;
    }

    /// <summary>Laravel's <c>Gate::defaultDenialResponse</c>: the answer when a check returns false or nothing.</summary>
    public Gate<TUser> DefaultDenialResponse(PolicyResult response)
    {
        if (response.IsAllowed)
            throw new ArgumentException("The default denial response must deny.", nameof(response));
        _defaultDenial = response;
        return this;
    }

    // ---------------------------------------------------------------- checking

    /// <inheritdoc/>
    public override bool Has(params string[] abilities)
    {
        ArgumentNullException.ThrowIfNull(abilities);
        foreach (var ability in abilities)
        {
            if (!_abilities.ContainsKey(ability))
                return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public override PolicyResult Inspect(IServiceProvider services, object? user, string ability)
        => Evaluate<object?>(services, Cast(user), ability, new GateArguments(0, null, null), policy: null, typeOnly: false);

    /// <inheritdoc/>
    public override PolicyResult Inspect<T>(IServiceProvider services, object? user, string ability, T argument)
    {
        var policy = argument is null ? null : services.GetService<IResourcePolicy<TUser, T>>();
        return Evaluate(services, Cast(user), ability, new GateArguments(1, argument, null), policy, typeOnly: false);
    }

    /// <inheritdoc/>
    public override PolicyResult Inspect<T1, T2>(IServiceProvider services, object? user, string ability, T1 first, T2 second)
    {
        var policy = first is null ? null : services.GetService<IResourcePolicy<TUser, T1>>();
        return Evaluate(services, Cast(user), ability, new GateArguments(2, first, second), policy, typeOnly: false);
    }

    /// <inheritdoc/>
    public override PolicyResult InspectFor<TResource>(IServiceProvider services, object? user, string ability)
    {
        var policy = services.GetService<IResourcePolicy<TUser, TResource>>();
        return Evaluate(services, Cast(user), ability, new GateArguments(0, null, null), policy, typeOnly: true);
    }

    internal override PolicyResult InspectPolicy<TPolicyUser, TResource>(IServiceProvider services, TPolicyUser user, string ability,
        TResource resource, IResourcePolicy<TPolicyUser, TResource> policy)
    {
        if (user is TUser typed && policy is IResourcePolicy<TUser, TResource> own)
            return Evaluate(services, typed, ability, new GateArguments(1, resource, null), own, typeOnly: false);
        return policy.Authorize(user, resource, ability);
    }

    private PolicyResult Evaluate<TResource>(IServiceProvider services, TUser? user, string ability, GateArguments args,
        IResourcePolicy<TUser, TResource>? policy, bool typeOnly)
    {
        ArgumentNullException.ThrowIfNull(ability);
        PolicyResult? result;
        try
        {
            result = CallBefore(user, ability, args);
            if (result is null)
            {
                if (policy is not null && TryPolicy(policy, user, ability, args, typeOnly, out var answered))
                    result = answered;
                else if (_abilities.TryGetValue(ability, out var defined) && (user is not null || defined.AllowsGuests))
                    result = defined.Invoke(user, args);
            }
            result = CallAfter(user, ability, result, args);
        }
        catch (AuthorizationException denied)
        {
            // Laravel's inspect() turns an AuthorizationException thrown in a callback into its response.
            return denied.Response;
        }
        Dispatch(services, user, ability, result, args);
        if (result is { } final)
            return final.IsAllowed || !final.FromBoolean ? final : _defaultDenial ?? final;
        return _defaultDenial ?? PolicyResult.Denied();
    }

    // A policy answers for its resource; it is never called for a guest (its user parameter is not nullable).
    // Returns false when the policy has no answer, so a defined ability may still answer (Laravel: no such method).
    private static bool TryPolicy<TResource>(IResourcePolicy<TUser, TResource> policy, TUser? user, string ability, GateArguments args, bool typeOnly, out PolicyResult? result)
    {
        result = null;
        if (user is null)
            return true;
        if (policy is IPolicyBefore<TUser> before && before.Before(user, ability) is { } early)
        {
            result = early;
            return true;
        }
        if (typeOnly)
        {
            result = policy.Authorize(user, ability);
            return result is not null;
        }
        result = policy.Authorize(user, (TResource)args.First!, ability);
        return true;
    }

    private PolicyResult? CallBefore(TUser? user, string ability, GateArguments args)
    {
        foreach (var hook in _before)
        {
            if (user is null && !hook.AllowsGuests)
                continue;
            if (hook.Invoke(user, ability, args) is { } answer)
                return answer;
        }
        return null;
    }

    private PolicyResult? CallAfter(TUser? user, string ability, PolicyResult? result, GateArguments args)
    {
        foreach (var hook in _after)
        {
            if (user is null && !hook.AllowsGuests)
                continue;
            var after = hook.Invoke(user, ability, result, args);
            result ??= after;
        }
        return result;
    }

    private static void Dispatch(IServiceProvider services, TUser? user, string ability, PolicyResult? result, GateArguments args)
    {
        if (services.GetService(typeof(IEventDispatcher)) is IEventDispatcher events && events.HasListeners<GateEvaluated>())
            events.Dispatch(new GateEvaluated(user, ability, result, args.ToArray()));
    }

    private static TUser? Cast(object? user) => user switch
    {
        null => null,
        TUser typed => typed,
        _ => throw new InvalidOperationException(
            $"The gate's user type is {typeof(TUser).Name}, but the user checked is a {user.GetType().Name}. " +
            $"Register the gate with AddGate<{user.GetType().Name}>() or pass a {typeof(TUser).Name}."),
    };

    private static T Argument<T>(string ability, GateArguments args, int index)
    {
        if (index >= args.Count)
            throw new ArgumentException($"The ability '{ability}' takes {index + 1} argument(s); the check passed {args.Count}.");
        var value = index == 0 ? args.First : args.Second;
        return value switch
        {
            T typed => typed,
            null when default(T) is null => default!,
            _ => throw new ArgumentException(
                $"The ability '{ability}' takes a {typeof(T).Name} as argument {index + 1}, not a {value?.GetType().Name ?? "null"}."),
        };
    }
}

/// <summary>
/// The gate of one request: <c>request.Gate()</c>, for the request's user, or <see cref="ForUser"/> for another.
/// Laravel's <c>Gate</c> facade methods.
/// </summary>
public readonly struct RequestGate
{
    private readonly IServiceProvider _services;
    private readonly Gate _gate;
    private readonly object? _user;

    internal RequestGate(IServiceProvider services, Gate gate, object? user)
    {
        _services = services;
        _gate = gate;
        _user = user;
    }

    /// <summary>Laravel's <c>Gate::forUser($user)</c>: the same gate for another user (null for a guest).</summary>
    public RequestGate ForUser(object? user) => new(_services, _gate, user);

    /// <summary>Laravel's <c>Gate::has</c>.</summary>
    public bool Has(params string[] abilities) => _gate.Has(abilities);

    /// <summary>Laravel's <c>Gate::inspect</c>.</summary>
    public PolicyResult Inspect(string ability) => _gate.Inspect(_services, _user, ability);

    /// <inheritdoc cref="Inspect(string)"/>
    public PolicyResult Inspect<T>(string ability, T argument) => _gate.Inspect(_services, _user, ability, argument);

    /// <inheritdoc cref="Inspect(string)"/>
    public PolicyResult Inspect<T1, T2>(string ability, T1 first, T2 second) => _gate.Inspect(_services, _user, ability, first, second);

    /// <summary>Laravel's <c>Gate::inspect($ability, Model::class)</c>: an ability without a model instance.</summary>
    public PolicyResult InspectFor<TResource>(string ability) => _gate.InspectFor<TResource>(_services, _user, ability);

    /// <summary>Laravel's <c>Gate::allows</c>.</summary>
    public bool Allows(string ability) => Inspect(ability).IsAllowed;

    /// <inheritdoc cref="Allows(string)"/>
    public bool Allows<T>(string ability, T argument) => Inspect(ability, argument).IsAllowed;

    /// <inheritdoc cref="Allows(string)"/>
    public bool Allows<T1, T2>(string ability, T1 first, T2 second) => Inspect(ability, first, second).IsAllowed;

    /// <summary>Laravel's <c>Gate::allows($ability, Model::class)</c>.</summary>
    public bool AllowsFor<TResource>(string ability) => InspectFor<TResource>(ability).IsAllowed;

    /// <summary>Laravel's <c>Gate::denies</c>.</summary>
    public bool Denies(string ability) => !Allows(ability);

    /// <inheritdoc cref="Denies(string)"/>
    public bool Denies<T>(string ability, T argument) => !Allows(ability, argument);

    /// <inheritdoc cref="Denies(string)"/>
    public bool Denies<T1, T2>(string ability, T1 first, T2 second) => !Allows(ability, first, second);

    /// <summary>Laravel's <c>Gate::check</c>: every ability is allowed.</summary>
    public bool Check(params string[] abilities)
    {
        foreach (var ability in abilities)
        {
            if (!Allows(ability))
                return false;
        }
        return true;
    }

    /// <summary>Laravel's <c>Gate::check($abilities, $argument)</c>.</summary>
    public bool Check<T>(IEnumerable<string> abilities, T argument)
    {
        foreach (var ability in abilities)
        {
            if (!Allows(ability, argument))
                return false;
        }
        return true;
    }

    /// <summary>Laravel's <c>Gate::any</c>: at least one ability is allowed.</summary>
    public bool Any(params string[] abilities)
    {
        foreach (var ability in abilities)
        {
            if (Allows(ability))
                return true;
        }
        return false;
    }

    /// <summary>Laravel's <c>Gate::any($abilities, $argument)</c>.</summary>
    public bool Any<T>(IEnumerable<string> abilities, T argument)
    {
        foreach (var ability in abilities)
        {
            if (Allows(ability, argument))
                return true;
        }
        return false;
    }

    /// <summary>Laravel's <c>Gate::none</c>: no ability is allowed.</summary>
    public bool None(params string[] abilities) => !Any(abilities);

    /// <summary>Laravel's <c>Gate::none($abilities, $argument)</c>.</summary>
    public bool None<T>(IEnumerable<string> abilities, T argument) => !Any(abilities, argument);

    /// <summary>Laravel's <c>Gate::authorize</c>: the allow, or an <see cref="AuthorizationException"/>.</summary>
    public PolicyResult Authorize(string ability) => Inspect(ability).Authorize();

    /// <inheritdoc cref="Authorize(string)"/>
    public PolicyResult Authorize<T>(string ability, T argument) => Inspect(ability, argument).Authorize();

    /// <inheritdoc cref="Authorize(string)"/>
    public PolicyResult Authorize<T1, T2>(string ability, T1 first, T2 second) => Inspect(ability, first, second).Authorize();

    /// <summary>Laravel's <c>Gate::authorize($ability, Model::class)</c>.</summary>
    public PolicyResult AuthorizeFor<TResource>(string ability) => InspectFor<TResource>(ability).Authorize();

    /// <summary>Laravel's <c>Gate::allowIf($condition, $message, $code)</c>: throws unless the condition holds.</summary>
    public PolicyResult AllowIf(bool condition, string? message = null, object? code = null)
        => (condition ? PolicyResult.Allow(message, code) : PolicyResult.Denied(message, code)).Authorize();

    /// <summary>Laravel's <c>Gate::allowIf(fn ($user) =&gt; ...)</c>: a guest is denied without calling the callback.</summary>
    public PolicyResult AllowIf<TUser>(Func<TUser, PolicyResult> condition, string? message = null, object? code = null) where TUser : class
        => _user is TUser user ? condition(user).Authorize() : PolicyResult.Denied(message, code).Authorize();

    /// <summary>Laravel's <c>Gate::denyIf($condition, $message, $code)</c>: throws when the condition holds.</summary>
    public PolicyResult DenyIf(bool condition, string? message = null, object? code = null)
        => (condition ? PolicyResult.Denied(message, code) : PolicyResult.Allow(message, code)).Authorize();
}

/// <summary>Registers the gate.</summary>
public static class GateServiceCollectionExtensions
{
    /// <summary>
    /// Registers the application's <see cref="Gate{TUser}"/> and runs <paramref name="define"/> on it (Laravel's
    /// <c>Gate::define</c>, <c>before</c> and <c>after</c> in <c>AppServiceProvider::boot</c>). Called again, it adds
    /// to the same gate. Define abilities at startup: the gate is not changed while requests are checked.
    /// </summary>
    public static IServiceCollection AddGate<TUser>(this IServiceCollection services, Action<Gate<TUser>>? define = null)
        where TUser : class
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.LastOrDefault(static d => d.ServiceType == typeof(Gate))?.ImplementationInstance;
        if (existing is not null and not Gate<TUser>)
            throw new InvalidOperationException($"A gate for {((Gate)existing).UserType.Name} is already registered; an application has one gate user type.");
        var gate = existing as Gate<TUser> ?? new Gate<TUser>();
        if (existing is null)
        {
            services.AddSingleton<Gate>(gate);
            services.AddSingleton(gate);
        }
        define?.Invoke(gate);
        return services;
    }
}

/// <summary><c>request.Gate()</c>.</summary>
public static class GateRequestExtensions
{
    /// <summary>
    /// The gate for this request's user (the one authentication set with <c>SetUser</c>; a guest when none). Throws when
    /// no gate is registered (<c>services.AddGate&lt;TUser&gt;()</c>).
    /// </summary>
    public static RequestGate Gate(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var gate = request.Services.GetService<Gate>()
            ?? throw new InvalidOperationException("request.Gate() needs a gate: call services.AddGate<TUser>(gate => ...).");
        return new RequestGate(request.Services, gate, request.GetItem<object>(AuthRequestExtensions.UserItemKey));
    }

    /// <summary>The gate for <paramref name="user"/> outside a request (a job or a command).</summary>
    public static RequestGate GateFor(this IServiceProvider services, object? user)
    {
        ArgumentNullException.ThrowIfNull(services);
        var gate = services.GetService<Gate>()
            ?? throw new InvalidOperationException("A gate check needs a gate: call services.AddGate<TUser>(gate => ...).");
        return new RequestGate(services, gate, user);
    }
}
