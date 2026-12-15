using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Broadcasting;

/// <summary>
/// What a channel rule decided. Laravel's callback returns <c>false</c> (403), a truthy value (allowed; on a
/// presence channel the value is the member's <c>user_info</c>) or anything else (try the next matching rule).
/// Member info that PHP finds falsy (<c>[]</c>, <c>{}</c>, <c>""</c>, <c>"0"</c>, <c>0</c>, <c>false</c>) is no
/// decision either, as in Laravel: <see cref="Member{T}"/> with an empty record or list falls through to 403.
/// </summary>
public sealed class ChannelAuthorization
{
    private ChannelAuthorization(int kind, object? info, Type? infoType)
    {
        Kind = kind;
        Info = info;
        InfoType = infoType;
    }

    /// <summary>Allowed; presence members get <c>user_info</c> <c>true</c>.</summary>
    public static ChannelAuthorization Allow { get; } = new(1, null, null);

    /// <summary>Denied (403).</summary>
    public static ChannelAuthorization Deny { get; } = new(2, null, null);

    /// <summary>No decision: the next rule whose pattern matches decides; none left is 403.</summary>
    public static ChannelAuthorization Pass { get; } = new(0, null, null);

    /// <summary>Allowed with the presence member's <c>user_info</c> (written through the broadcasting JSON metadata).</summary>
    public static ChannelAuthorization Member<T>(T info) => info is null ? Pass : new(1, info, typeof(T));

    /// <summary>Allowed with <c>user_info</c> given as JSON.</summary>
    public static ChannelAuthorization Member(JsonNode? info) => info is null ? Pass : new(1, info, typeof(JsonNode));

    internal int Kind { get; }

    public bool IsAllowed => Kind == 1;

    public bool IsDenied => Kind == 2;

    internal object? Info { get; }

    internal Type? InfoType { get; }

    public static implicit operator ChannelAuthorization(bool allowed) => allowed ? Allow : Deny;
}

/// <summary>The channel being authorized: the user, the pattern's parameters, the request and its services.</summary>
public sealed class ChannelAuthContext
{
    internal ChannelAuthContext(object user, string channel, IReadOnlyDictionary<string, string> parameters, Request request, CancellationToken cancellationToken)
    {
        User = user;
        Channel = channel;
        Parameters = parameters;
        Request = request;
        CancellationToken = cancellationToken;
    }

    /// <summary>The signed-in user.</summary>
    public object User { get; }

    /// <summary>The channel name without its <c>private-</c>, <c>private-encrypted-</c> or <c>presence-</c> prefix.</summary>
    public string Channel { get; }

    /// <summary>The <c>{placeholder}</c> values of the matched pattern.</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; }

    public Request Request { get; }

    public IServiceProvider Services => Request.Services;

    public CancellationToken CancellationToken { get; }

    /// <summary>A placeholder value: <c>context["post"]</c>.</summary>
    public string this[string name] => Parameters[name];
}

/// <summary>A channel rule.</summary>
public delegate ValueTask<ChannelAuthorization> ChannelRule(ChannelAuthContext context);

/// <summary>
/// The channel authorization rules (Laravel's <c>routes/channels.php</c>). Patterns use <c>{name}</c> placeholders
/// that match one dot-free segment, and are tried in registration order.
/// </summary>
public sealed class BroadcastChannels
{
    private readonly List<(string Pattern, Regex Regex, string[] Names, ChannelRule Rule)> _rules = [];

    /// <summary>The registered patterns in order.</summary>
    public IReadOnlyList<string> Patterns => _rules.Select(r => r.Pattern).ToArray();

    /// <summary>
    /// Writes member info as JSON through the broadcasting metadata; set by the <see cref="BroadcastManager"/> that
    /// owns these rules, so <see cref="AuthorizeAsync"/> judges member info exactly as <c>/broadcasting/auth</c> does.
    /// </summary>
    internal Func<object, Type, JsonNode?>? Serializer { get; set; }

    /// <summary>Adds a rule (<c>Broadcast::channel($pattern, $callback)</c>).</summary>
    public BroadcastChannels Channel(string pattern, ChannelRule rule)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        var (regex, names) = Compile(pattern);
        _rules.Add((pattern, regex, names, rule));
        return this;
    }

    /// <summary>A rule for users of type <typeparamref name="TUser"/>; any other user is denied.</summary>
    public BroadcastChannels Channel<TUser>(string pattern, Func<TUser, ChannelAuthContext, ValueTask<ChannelAuthorization>> rule)
        where TUser : class
        => Channel(pattern, context => context.User is TUser user ? rule(user, context) : ValueTask.FromResult(ChannelAuthorization.Deny));

    /// <summary>A synchronous rule for users of type <typeparamref name="TUser"/>.</summary>
    public BroadcastChannels Channel<TUser>(string pattern, Func<TUser, ChannelAuthContext, ChannelAuthorization> rule)
        where TUser : class
        => Channel(pattern, context => ValueTask.FromResult(context.User is TUser user ? rule(user, context) : ChannelAuthorization.Deny));

    /// <summary>
    /// Laravel's <c>verifyUserCanAccessChannel</c>: the first rule that matches and decides wins; no decision is denied.
    /// A rule that allows with PHP-falsy member info made no decision (<c>elseif ($result)</c>). Member info is judged
    /// as the JSON the endpoint would send (an empty record is <c>{}</c>, so it denies), through the broadcasting
    /// metadata. Rules used without a broadcast manager judge CLR values: null, false, 0, <c>""</c>, <c>"0"</c>, empty
    /// collections and empty JSON are falsy, and any other object is truthy.
    /// </summary>
    public async ValueTask<ChannelAuthorization> AuthorizeAsync(object user, string channel, Request request, CancellationToken cancellationToken = default)
        => (await AuthorizeWithInfoAsync(user, channel, request, Serializer, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary><see cref="AuthorizeAsync"/>, with the member info as JSON (through <paramref name="serialize"/> when given).</summary>
    internal async ValueTask<(ChannelAuthorization Result, JsonNode? Info)> AuthorizeWithInfoAsync(
        object user, string channel, Request request, Func<object, Type, JsonNode?>? serialize, CancellationToken cancellationToken)
    {
        foreach (var (_, regex, names, rule) in _rules)
        {
            var match = regex.Match(channel);
            if (!match.Success)
                continue;
            var parameters = new Dictionary<string, string>(names.Length, StringComparer.Ordinal);
            for (var i = 0; i < names.Length; i++)
                parameters[names[i]] = match.Groups[i + 1].Value;
            var result = await rule(new ChannelAuthContext(user, channel, parameters, request, cancellationToken)).ConfigureAwait(false);
            if (result.Kind == 0)
                continue;
            if (!result.IsAllowed || result.Info is null)
                return (result, null);
            var info = result.Info as JsonNode ?? serialize?.Invoke(result.Info, result.InfoType!);
            var truthy = info is not null || serialize is not null ? PhpTruthiness.IsTruthy(info) : PhpTruthiness.IsTruthy(result.Info);
            if (truthy)
                return (result, info);
        }
        return (ChannelAuthorization.Deny, null);
    }

    /// <summary>
    /// <c>{name}</c> matches <c>[^.]+</c>; the rest of the pattern is literal (Laravel puts it into the regex unescaped,
    /// so its <c>.</c> also matches any character: a recorded difference).
    /// </summary>
    internal static (Regex Regex, string[] Names) Compile(string pattern)
    {
        var names = new List<string>();
        var regex = new System.Text.StringBuilder("^");
        var position = 0;
        foreach (Match placeholder in Regex.Matches(pattern, @"\{(.*?)\}"))
        {
            regex.Append(Regex.Escape(pattern[position..placeholder.Index]));
            regex.Append("([^.]+)");
            var name = placeholder.Groups[1].Value;
            var colon = name.IndexOf(':', StringComparison.Ordinal);
            names.Add(colon < 0 ? name : name[..colon]); // {post:int}: the key type of a bound model
            position = placeholder.Index + placeholder.Length;
        }
        regex.Append(Regex.Escape(pattern[position..])).Append('$');
        return (new Regex(regex.ToString(), RegexOptions.CultureInvariant), names.ToArray());
    }

    /// <summary>Laravel's <c>normalizeChannelName</c>.</summary>
    public static string NormalizeChannelName(string channel)
    {
        foreach (var prefix in (ReadOnlySpan<string>)["private-encrypted-", "private-", "presence-"])
        {
            if (channel.StartsWith(prefix, StringComparison.Ordinal))
                return channel[prefix.Length..];
        }
        return channel;
    }

    internal static bool IsGuarded(string channel)
        => channel.StartsWith("private-", StringComparison.Ordinal) || channel.StartsWith("presence-", StringComparison.Ordinal);
}

/// <summary>
/// <c>/broadcasting/auth</c> (Laravel's <c>Broadcast::routes()</c> and <c>BroadcastController::authenticate</c>).
/// </summary>
public static class BroadcastingAuthRoutes
{
    private static readonly Regex SocketId = new(@"\A\d+\.\d+\z", RegexOptions.CultureInvariant);
    private static readonly Regex ChannelName = new(@"\A#?[-a-zA-Z0-9_=@,.;]+\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Maps <c>GET|POST /broadcasting/auth</c> in the web group (session, CSRF, session user), as
    /// <c>Broadcast::routes()</c> does with the <c>web</c> middleware.
    /// </summary>
    public static IRouter MapBroadcastingAuth(this IRouter router, string path = "/broadcasting/auth")
    {
        router.Web().Group(web =>
        {
            web.Get(path, static (_, request) => AuthenticateAsync(request));
            web.Post(path, static (_, request) => AuthenticateAsync(request));
        });
        return router;
    }

    /// <summary>Authorizes the request's channel for its user and returns the signed response.</summary>
    public static async ValueTask<Response> AuthenticateAsync(Request request)
    {
        if (request.IsWeb())
            request.Session().Reflash();
        var manager = request.Services.GetRequiredService<IBroadcastManager>();
        var input = await ReadInputAsync(request).ConfigureAwait(false);
        if (input.Error is { } error)
            return error;
        var channel = input.Channel;
        var socket = input.Socket;

        var credentials = (manager as BroadcastManager)?.Credentials;
        if (credentials is null)
            return Response.Empty(200); // The log and null broadcasters authorize nothing and answer an empty 200.

        if (string.IsNullOrEmpty(channel))
            return Response.Forbidden("This action is unauthorized.");
        var user = request.GetItem<object>(AuthRequestExtensions.UserItemKey);
        // Laravel answers a public channel through its presence branch and fails without a user; LaraNet denies it.
        if (!BroadcastChannels.IsGuarded(channel) || user is null)
            return Response.Forbidden("This action is unauthorized.");

        var normalized = BroadcastChannels.NormalizeChannelName(channel);
        var broadcastManager = manager as BroadcastManager;
        var (result, memberInfo) = await manager.Channels.AuthorizeWithInfoAsync(user, normalized, request,
            broadcastManager is null ? null : broadcastManager.Serialize, request.Aborted).ConfigureAwait(false);
        if (!result.IsAllowed)
            return Response.Forbidden("This action is unauthorized.");

        // The Pusher SDK's validation: Laravel lets its PusherException surface as a 500; LaraNet answers 400.
        if (!ChannelName.IsMatch(channel))
            return Response.BadRequest("Invalid channel name " + channel);
        if (socket is null || !SocketId.IsMatch(socket))
            return Response.BadRequest("Invalid socket ID " + socket);

        string? channelData = null;
        if (!channel.StartsWith("private", StringComparison.Ordinal))
        {
            var identifier = user is IBroadcastIdentifiable identifiable
                ? identifiable.BroadcastIdentifier
                : manager.Options.UserIdentifier?.Invoke(user)
                  ?? throw new InvalidOperationException(
                      $"Presence channels need the user's id: implement IBroadcastIdentifiable on {user.GetType().Name} or set BroadcastingOptions.UserIdentifier.");
            var data = new PhpArray();
            data.Set("user_id", identifier);
            var info = result.Info is null ? JsonValue.Create(true) : memberInfo;
            if (PhpTruthiness.IsTruthy(info))
                data.Set("user_info", new RawJson(BroadcastPayload.EncodeNode(info)));
            channelData = PhpJson.Encode(data);
        }

        var response = new PhpArray();
        response.Set("auth", BroadcastSignatures.ChannelAuth(credentials.Key, credentials.Secret, socket, channel, channelData));
        if (channelData is not null)
            response.Set("channel_data", channelData);
        if (BroadcastPayload.IsEncrypted(channel))
        {
            if (credentials.EncryptionMasterKey is null)
                return Response.InternalServerError("You must specify an encryption master key to authorize an encrypted channel");
            response.Set("shared_secret", Convert.ToBase64String(BroadcastPayload.SharedSecret(channel, credentials.EncryptionMasterKey)));
        }
        // Laravel's JsonResponse encodes with json_encode flags 0 (Reverb's HTTP API uses Symfony's hex flags).
        return Response.Utf8(System.Text.Encoding.UTF8.GetBytes(PhpJson.Encode(response)), "application/json");
    }

    private readonly record struct AuthInput(string? Channel, string? Socket, Response? Error);

    /// <summary>Laravel's <c>$request->input()</c>: the body (form or JSON) over the query string.</summary>
    private static async ValueTask<AuthInput> ReadInputAsync(Request request)
    {
        string? channel = request.Query("channel_name");
        string? socket = request.Query("socket_id");
        var contentType = request.Raw?.ContentType ?? request.Header("Content-Type");
        if (FormBinding.IsFormContentType(contentType))
        {
            var form = await FormBinding.ReadAsync(request).ConfigureAwait(false);
            if (form.Error is { } error)
                return new(null, null, error);
            if (form.Form!.TryGetValue("channel_name", out var c))
                channel = c.Count == 1 ? c[0] : null;
            if (form.Form.TryGetValue("socket_id", out var s))
                socket = s.Count == 1 ? s[0] : null;
        }
        else if (contentType is not null && contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            JsonObject? body;
            try
            {
                body = await request.JsonAsync(BroadcastJsonContext.Default.JsonObject, request.Aborted).ConfigureAwait(false);
            }
            catch (System.Text.Json.JsonException)
            {
                body = null;
            }
            if (body is not null)
            {
                if (body.TryGetPropertyValue("channel_name", out var c))
                    channel = c is JsonValue cv && cv.GetValueKind() == System.Text.Json.JsonValueKind.String ? cv.GetValue<string>() : null;
                if (body.TryGetPropertyValue("socket_id", out var s))
                    socket = s is JsonValue sv ? sv.ToJsonString().Trim('"') : null;
            }
        }
        return new(channel, socket, null);
    }
}

/// <summary>
/// A channel rule class (Laravel's channel classes, <c>php artisan make:channel</c>). Its <c>Join</c> method takes the
/// user first, then the pattern's placeholders by name (<c>string</c>, <c>int</c>, <c>long</c>, <c>Guid</c>, or a
/// model bound through <c>IRouteModelBinder</c>, keyed by the placeholder's <c>{post:int}</c> constraint, string by
/// default; a missing model is 403), then services, <see cref="ChannelAuthContext"/>, <see cref="Request"/> or a
/// <see cref="CancellationToken"/>. <c>[Can&lt;TUser&gt;(ability, nameof(post))]</c> asks the M4 policy first. It
/// returns <c>bool</c>, <see cref="ChannelAuthorization"/> or the presence member's info (null passes), optionally
/// as a <c>Task</c> or <c>ValueTask</c>. The generator registers every such class in
/// <c>LaraNet.Generated.GeneratedBroadcastChannels.Map(channels)</c>, ordered by <see cref="Order"/> then name.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class BroadcastChannelAttribute(string pattern) : Attribute
{
    public string Pattern { get; } = pattern;

    /// <summary>Rules are tried in ascending order (Laravel tries them in registration order).</summary>
    public int Order { get; set; }
}

/// <summary>PHP truthiness of a channel rule's member info: <c>[]</c>, <c>{}</c>, <c>0</c>, <c>""</c>, <c>"0"</c>, <c>false</c> and <c>null</c> are falsy.</summary>
internal static class PhpTruthiness
{
    public static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null => false,
            System.Text.Json.JsonValueKind.String => v.GetValue<string>() is not ("" or "0"),
            System.Text.Json.JsonValueKind.Number => !(double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == 0),
            _ => true,
        },
        _ => true,
    };

    /// <summary>The same rules on a CLR value, when no JSON serializer is at hand.</summary>
    public static bool IsTruthy(object? value) => value switch
    {
        null => false,
        JsonNode node => IsTruthy(node),
        bool b => b,
        string s => s is not ("" or "0"),
        int i => i != 0,
        long l => l != 0,
        double d => d != 0,
        decimal m => m != 0,
        System.Collections.ICollection c => c.Count > 0,
        _ => true,
    };
}
