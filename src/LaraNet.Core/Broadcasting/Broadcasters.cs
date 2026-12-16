using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting.Server;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting;

/// <summary>
/// A broadcast driver (Laravel's <c>Broadcaster</c> contract, <c>broadcast(array $channels, $event, array $payload)</c>).
/// The socket <c>toOthers()</c> excludes comes separately instead of as the payload's <c>socket</c> key.
/// </summary>
public interface IBroadcaster
{
    /// <summary>Broadcasts <paramref name="payload"/> as <paramref name="eventName"/> on <paramref name="channels"/> (full names).</summary>
    Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default);
}

/// <summary>A broadcast that failed (Laravel's <c>BroadcastException</c>).</summary>
public sealed class BroadcastException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Payload encoding shared by the broadcasters: PHP's <c>json_encode</c> of the payload array.</summary>
public static class BroadcastPayload
{
    /// <summary>
    /// The payload as Laravel's broadcasters encode it (<c>json_encode($payload)</c>): <c>/</c> as <c>\/</c>, non-ASCII
    /// as <c>\uXXXX</c>, an empty payload as <c>[]</c> (a PHP array). Nested empty objects stay <c>{}</c>.
    /// </summary>
    public static string Encode(JsonObject payload)
    {
        if (payload.Count == 0)
            return "[]";
        var builder = new StringBuilder(128);
        WriteNode(builder, payload);
        return builder.ToString();
    }

    /// <summary>Any JSON node, PHP-encoded.</summary>
    public static string EncodeNode(JsonNode? node)
    {
        var builder = new StringBuilder(64);
        WriteNode(builder, node);
        return builder.ToString();
    }

    private static void WriteNode(StringBuilder output, JsonNode? node)
    {
        switch (node)
        {
            case null:
                output.Append("null");
                break;
            case JsonObject obj:
                output.Append('{');
                var first = true;
                foreach (var (key, value) in obj)
                {
                    if (!first)
                        output.Append(',');
                    first = false;
                    PhpJson.WriteString(output, key);
                    output.Append(':');
                    WriteNode(output, value);
                }
                output.Append('}');
                break;
            case JsonArray array:
                output.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                        output.Append(',');
                    WriteNode(output, array[i]);
                }
                output.Append(']');
                break;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        PhpJson.WriteString(output, value.TryGetValue<string>(out var text) ? text : JsonDocument.Parse(value.ToJsonString()).RootElement.GetString()!);
                        break;
                    case JsonValueKind.Number:
                        var raw = value.ToJsonString();
                        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0 && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
                            output.Append(l.ToString(CultureInfo.InvariantCulture));
                        else
                            PhpJson.WriteDouble(output, double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
                        break;
                    case JsonValueKind.True:
                        output.Append("true");
                        break;
                    case JsonValueKind.False:
                        output.Append("false");
                        break;
                    default:
                        output.Append("null");
                        break;
                }
                break;
        }
    }

    /// <summary>Encrypts <paramref name="data"/> for a <c>private-encrypted-</c> channel: <c>{"nonce":..,"ciphertext":..}</c>.</summary>
    public static string Encrypt(string channel, string data, byte[] masterKey)
    {
        var key = SharedSecret(channel, masterKey);
        var nonce = RandomNumberGenerator.GetBytes(SecretBox.NonceSize);
        var box = SecretBox.Seal(Encoding.UTF8.GetBytes(data), nonce, key);
        return "{\"nonce\":" + PhpJson.EscapeString(Convert.ToBase64String(nonce)) + ",\"ciphertext\":" + PhpJson.EscapeString(Convert.ToBase64String(box)) + "}";
    }

    /// <summary><c>SHA256(channel + master key)</c>: the per-channel key of an encrypted channel (pusher-php-server's <c>generate_shared_secret</c>).</summary>
    public static byte[] SharedSecret(string channel, byte[] masterKey)
    {
        if (!IsEncrypted(channel))
            throw new BroadcastException($"You must specify a channel of the form private-encrypted-* for E2E encryption. Got {channel}");
        var name = Encoding.UTF8.GetBytes(channel);
        var input = new byte[name.Length + masterKey.Length];
        name.CopyTo(input, 0);
        masterKey.CopyTo(input, name.Length);
        return SHA256.HashData(input);
    }

    public static bool IsEncrypted(string channel) => channel.StartsWith("private-encrypted-", StringComparison.Ordinal);
}

/// <summary>
/// The <c>pusher</c> (and <c>reverb</c>) driver: <c>POST /apps/{id}/events</c> on a Pusher-protocol server, signed as
/// pusher-php-server signs it. Up to 100 channels per request; each encrypted channel gets its own request.
/// </summary>
public sealed class PusherBroadcaster(PusherConnectionOptions options, HttpClient http) : IBroadcaster
{
    public PusherConnectionOptions Options { get; } = options;

    public async Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
    {
        var data = BroadcastPayload.Encode(payload);
        var encrypted = channels.Where(BroadcastPayload.IsEncrypted).ToList();
        var plain = channels.Where(c => !BroadcastPayload.IsEncrypted(c)).ToList();
        foreach (var chunk in plain.Chunk(100))
            await TriggerAsync(chunk, eventName, data, socketId, cancellationToken).ConfigureAwait(false);
        foreach (var channel in encrypted)
        {
            var key = Options.EncryptionMasterKey ?? throw new BroadcastException("Pusher error: You must specify an encryption master key to broadcast to an encrypted channel.");
            await TriggerAsync([channel], eventName, BroadcastPayload.Encrypt(channel, data, key), socketId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TriggerAsync(IReadOnlyList<string> channels, string eventName, string data, string? socketId, CancellationToken cancellationToken)
    {
        var body = new PhpArray();
        body.Set("name", eventName);
        body.Set("data", data);
        if (channels.Count == 1)
            body.Set("channel", channels[0]);
        else
        {
            var list = new PhpArray(channels.Count);
            foreach (var c in channels)
                list.Add(c);
            body.Set("channels", list);
        }
        if (socketId is not null)
            body.Set("socket_id", socketId);
        var json = Encoding.UTF8.GetBytes(PhpJson.Encode(body));
        var path = $"/apps/{Options.AppId}/events";
        var parameters = BroadcastSignatures.SignRequest(Options.Key, Options.Secret, "POST", path, json, Options.Time.GetUtcNow().ToUnixTimeSeconds());
        var query = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        var url = $"{Options.Scheme}://{Options.Host}:{Options.Port}{Options.Path.TrimEnd('/')}{path}?{query}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(json) { Headers = { ContentType = new("application/json") } },
        };
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new BroadcastException($"Pusher error: {error.Message}.", error);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new BroadcastException($"Pusher error: {(int)response.StatusCode} {text}.");
            }
        }
    }
}

/// <summary>Where the <c>pusher</c> driver sends events: Laravel's <c>broadcasting.connections.pusher</c> (or <c>reverb</c>).</summary>
public sealed class PusherConnectionOptions
{
    public required string AppId { get; init; }
    public required string Key { get; init; }
    public required string Secret { get; init; }
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 8080;
    public string Scheme { get; init; } = "http";
    /// <summary>The server's path prefix (Reverb's <c>path</c>).</summary>
    public string Path { get; init; } = string.Empty;
    /// <summary>The 32-byte master key of encrypted channels (<c>encryption_master_key_base64</c>, decoded).</summary>
    public byte[]? EncryptionMasterKey { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// The <c>laranet</c> driver: the websocket server running in this process. No HTTP hop; the server fans the event
/// out to other nodes through its scaling provider.
/// </summary>
public sealed class ServerBroadcaster(BroadcastServer server, string appId, byte[]? encryptionMasterKey = null) : IBroadcaster
{
    public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
    {
        var data = BroadcastPayload.Encode(payload);
        var plain = channels.Where(c => !BroadcastPayload.IsEncrypted(c)).ToList();
        var tasks = new List<Task>(2);
        if (plain.Count > 0)
            tasks.Add(server.TriggerAsync(appId, plain, eventName, data, socketId));
        foreach (var channel in channels)
        {
            if (!BroadcastPayload.IsEncrypted(channel))
                continue;
            var key = encryptionMasterKey ?? throw new BroadcastException("You must specify an encryption master key to broadcast to an encrypted channel.");
            tasks.Add(server.TriggerAsync(appId, [channel], eventName, BroadcastPayload.Encrypt(channel, data, key), socketId));
        }
        return Task.WhenAll(tasks);
    }
}

/// <summary>The <c>log</c> driver: Laravel's message, at Information.</summary>
public sealed class LogBroadcaster(ILogger logger) : IBroadcaster
{
    public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
    {
        var json = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 4 });
        logger.LogInformation("Broadcasting [{Event}] on channels [{Channels}] with payload:{NewLine}{Payload}", eventName, string.Join(", ", channels), Environment.NewLine, json);
        return Task.CompletedTask;
    }
}

/// <summary>The <c>null</c> driver.</summary>
public sealed class NullBroadcaster : IBroadcaster
{
    public static readonly NullBroadcaster Instance = new();

    public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
