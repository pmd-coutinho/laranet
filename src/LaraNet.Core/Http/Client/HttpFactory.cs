using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using LaraNet.Core.Events;
using LaraNet.Core.Http.Client.Events;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Http.Client
{
    /// <summary>
    /// What <c>services.AddHttp(o =&gt; ...)</c> configures: named clients (Laravel's HTTP macros), options applied to
    /// every request (<c>Http::globalOptions</c>) and global middleware.
    /// </summary>
    public sealed class HttpClientOptions
    {
        internal readonly Dictionary<string, Action<PendingRequest>> Clients = new(StringComparer.Ordinal);
        internal readonly List<Action<PendingRequest>> GlobalOptions = [];
        internal readonly List<Func<ClientRequest, ClientRequest>> RequestMiddlewares = [];
        internal readonly List<Func<ClientResponse, ClientResponse>> ResponseMiddlewares = [];

        /// <summary>The default response-body limit: 64 MiB.</summary>
        public const long DefaultMaxResponseSize = 64L * 1024 * 1024;

        /// <summary>
        /// The most bytes a response body may have, after decompression, unless a request sets its own with
        /// <see cref="PendingRequest.MaxResponseSize"/>: 64 MiB by default, null for no limit. Guzzle has no limit (PHP's
        /// <c>memory_limit</c> ends one request); a .NET process serves every request, so one compressed response that
        /// grows to gigabytes would end them all. A longer body fails with <see cref="ResponseTooLargeException"/>.
        /// </summary>
        public long? MaxResponseSize { get; set; } = DefaultMaxResponseSize;

        /// <summary>Sets <see cref="MaxResponseSize"/>; null removes the default limit for every request.</summary>
        public HttpClientOptions WithMaxResponseSize(long? bytes)
        {
            if (bytes is { } value)
                ArgumentOutOfRangeException.ThrowIfNegative(value);
            MaxResponseSize = bytes;
            return this;
        }

        /// <summary>A named client: <c>http.Client("github")</c> starts a request configured by <paramref name="configure"/>.</summary>
        public HttpClientOptions Client(string name, Action<PendingRequest> configure)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(configure);
            Clients[name] = configure;
            return this;
        }

        /// <summary>Laravel's <c>Http::globalOptions</c>: runs on every new request before its own configuration.</summary>
        public HttpClientOptions Global(Action<PendingRequest> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            GlobalOptions.Add(configure);
            return this;
        }

        /// <summary>Laravel's <c>Http::globalRequestMiddleware</c>: changes every request before it is sent.</summary>
        public HttpClientOptions RequestMiddleware(Func<ClientRequest, ClientRequest> middleware)
        {
            ArgumentNullException.ThrowIfNull(middleware);
            RequestMiddlewares.Add(middleware);
            return this;
        }

        /// <summary>Laravel's <c>Http::globalResponseMiddleware</c>: changes every response as it arrives.</summary>
        public HttpClientOptions ResponseMiddleware(Func<ClientResponse, ClientResponse> middleware)
        {
            ArgumentNullException.ThrowIfNull(middleware);
            ResponseMiddlewares.Add(middleware);
            return this;
        }
    }

    /// <summary>The fake's view of the factory (LaraNet.Testing's <c>Http.Fake</c>).</summary>
    internal interface IHttpFakeSeam
    {
        /// <summary>A stubbed response, or null to send the request for real. Throws <see cref="StrayRequestException"/> when stray requests are prevented.</summary>
        ValueTask<ClientResponse?> StubAsync(ClientRequest request, CancellationToken ct);

        /// <summary>Records a request and its response (null for a failed connection).</summary>
        void Record(ClientRequest request, ClientResponse? response);
    }

    /// <summary>
    /// Laravel's HTTP <c>Factory</c> (the <c>Http</c> facade): starts <see cref="PendingRequest"/>s and pools. A singleton
    /// from <c>services.AddHttp()</c>; inject it. The connections are shared: one handler per TLS and private-network
    /// setting for the whole process (four at most; the connect timeout travels with each request), never an <see cref="HttpClient"/> per request.
    /// </summary>
    public sealed class HttpFactory
    {
        private static readonly ConcurrentDictionary<(bool Verify, bool DenyPrivate), HttpClient> s_clients = new();
        private static volatile HttpClient? s_client0; // verify=true,  denyPrivate=false
        private static volatile HttpClient? s_client1; // verify=false, denyPrivate=false
        private static volatile HttpClient? s_client2; // verify=true,  denyPrivate=true
        private static volatile HttpClient? s_client3; // verify=false, denyPrivate=true
        private readonly IServiceProvider? _services;
        private IEventDispatcher? _events;
        private bool _eventsResolved;

        /// <summary>A factory with <paramref name="options"/>; <paramref name="services"/> supplies the event dispatcher.</summary>
        public HttpFactory(HttpClientOptions? options = null, IServiceProvider? services = null)
        {
            Options = options ?? new HttpClientOptions();
            _services = services;
        }

        internal HttpClientOptions Options { get; }

        /// <summary>The fake, while one is installed (guarded by <see cref="TestingHooks.On"/>).</summary>
        internal IHttpFakeSeam? Fake { get; set; }

        /// <summary>How many distinct handlers this process has created.</summary>
        internal static int HandlerCount => s_clients.Count;

        // Bitmask of which of the 4 shared clients this factory has used (zero lookup/allocation on the hot path).
        private int _usedMask;

        /// <summary>The shared clients (one per handler) this factory's requests have used.</summary>
        internal IReadOnlyCollection<HttpClient> HandlersUsed
        {
            get
            {
                var mask = Volatile.Read(ref _usedMask);
                var list = new List<HttpClient>(4);
                if ((mask & 1) != 0 && s_client0 is { } c0) list.Add(c0);
                if ((mask & 2) != 0 && s_client1 is { } c1) list.Add(c1);
                if ((mask & 4) != 0 && s_client2 is { } c2) list.Add(c2);
                if ((mask & 8) != 0 && s_client3 is { } c3) list.Add(c3);
                return list;
            }
        }

        internal HttpClient Use(bool verify, bool denyPrivate)
        {
            var bit = (verify ? 0 : 1) | (denyPrivate ? 2 : 0);
            var client = bit switch
            {
                0 => s_client0 ??= ClientFor(true, false),
                1 => s_client1 ??= ClientFor(false, false),
                2 => s_client2 ??= ClientFor(true, true),
                _ => s_client3 ??= ClientFor(false, true),
            };
            var flag = 1 << bit;
            if ((Volatile.Read(ref _usedMask) & flag) == 0)
                Interlocked.Or(ref _usedMask, flag);
            return client;
        }

        internal IEventDispatcher? Events
        {
            get
            {
                if (!_eventsResolved)
                {
                    _events = _services?.GetService<IEventDispatcher>();
                    _eventsResolved = true;
                }
                return _events;
            }
        }

        /// <summary>A new request with the global options.</summary>
        public PendingRequest Request()
        {
            var request = new PendingRequest(this);
            foreach (var configure in Options.GlobalOptions)
                configure(request);
            return request;
        }

        /// <summary>A new request without the global options and global middleware (Laravel's <c>withoutGlobalConfiguration</c>).</summary>
        public PendingRequest WithoutGlobalConfiguration() => new(this) { UsesGlobalMiddleware = false };

        /// <summary>A request from the named client (a macro in Laravel).</summary>
        public PendingRequest Client(string name)
        {
            if (!Options.Clients.TryGetValue(name, out var configure))
                throw new InvalidOperationException($"No HTTP client named '{name}': add it with services.AddHttp(o => o.Client(\"{name}\", r => ...)).");
            var request = Request();
            configure(request);
            return request;
        }

        /// <summary><c>Http::withHeaders</c>.</summary>
        public PendingRequest WithHeaders(IEnumerable<KeyValuePair<string, string>> headers) => Request().WithHeaders(headers);

        /// <summary><c>Http::withToken</c>.</summary>
        public PendingRequest WithToken(string token, string type = "Bearer") => Request().WithToken(token, type);

        /// <summary><c>Http::baseUrl</c>.</summary>
        public PendingRequest BaseUrl(string url) => Request().BaseUrl(url);

        /// <summary><c>Http::asForm</c>.</summary>
        public PendingRequest AsForm() => Request().AsForm();

        /// <summary><c>Http::acceptJson</c>.</summary>
        public PendingRequest AcceptJson() => Request().AcceptJson();

        /// <summary><c>Http::timeout</c>.</summary>
        public PendingRequest Timeout(TimeSpan timeout) => Request().Timeout(timeout);

        /// <summary><c>Http::retry</c>.</summary>
        public PendingRequest Retry(int times, int sleepMilliseconds = 0, Func<Exception, PendingRequest, bool>? when = null, bool throwOnFailure = true)
            => Request().Retry(times, sleepMilliseconds, when, throwOnFailure);

        internal bool HasAnyEventListeners()
        {
            var events = Events;
            return events is not null
                && (events.HasListeners<RequestSending>() || events.HasListeners<ResponseReceived>() || events.HasListeners<ConnectionFailed>());
        }

        /// <summary><c>Http::get</c>.</summary>
        public Task<ClientResponse> GetAsync(string url, object? query = null, CancellationToken ct = default)
        {
            if (query is null
                && Options.GlobalOptions.Count == 0
                && Options.RequestMiddlewares.Count == 0
                && Options.ResponseMiddlewares.Count == 0
                && (!TestingHooks.On || Fake is null)
                && !HasAnyEventListeners())
            {
                return PendingRequest.SendSimpleGetAsync(this, url, ct);
            }
            return Request().GetAsync(url, query, ct);
        }

        /// <summary><c>Http::head</c>.</summary>
        public Task<ClientResponse> HeadAsync(string url, object? query = null, CancellationToken ct = default) => Request().HeadAsync(url, query, ct);

        /// <summary><c>Http::post</c>.</summary>
        public Task<ClientResponse> PostAsync(string url, object? data = null, CancellationToken ct = default) => Request().PostAsync(url, data, ct);

        /// <summary><c>Http::put</c>.</summary>
        public Task<ClientResponse> PutAsync(string url, object? data = null, CancellationToken ct = default) => Request().PutAsync(url, data, ct);

        /// <summary><c>Http::patch</c>.</summary>
        public Task<ClientResponse> PatchAsync(string url, object? data = null, CancellationToken ct = default) => Request().PatchAsync(url, data, ct);

        /// <summary><c>Http::delete</c>.</summary>
        public Task<ClientResponse> DeleteAsync(string url, object? data = null, CancellationToken ct = default) => Request().DeleteAsync(url, data, ct);

        /// <summary>
        /// Laravel's <c>Http::pool(fn (Pool $pool) =&gt; [...], $concurrency)</c>: sends the requests added to the pool
        /// concurrently (at most <paramref name="concurrency"/> at once) and returns their results in the order they were
        /// added, by index or by the name given with <see cref="Pool.As"/>.
        /// </summary>
        public async Task<PoolResults> PoolAsync(Action<Pool> build, int? concurrency = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(build);
            var pool = new Pool(this);
            build(pool);
            var entries = pool.Entries;
            var results = new PoolResults.Entry[entries.Count];
            using var gate = concurrency is > 0 ? new SemaphoreSlim(concurrency.Value) : null;
            var tasks = new Task[entries.Count];
            for (var i = 0; i < entries.Count; i++)
            {
                var index = i;
                tasks[i] = Run(index);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            return new PoolResults(results);

            async Task Run(int index)
            {
                var (key, send) = entries[index];
                if (gate is not null)
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    results[index] = new PoolResults.Entry(key, await send(ct).ConfigureAwait(false), null);
                }
                catch (Exception error) when (error is HttpClientException or StrayRequestException or InvalidOperationException)
                {
                    // Laravel's pool keeps a connection failure (and a thrown request) as the request's value.
                    results[index] = new PoolResults.Entry(key, error is RequestException { Response: { } response } ? response : null, error);
                }
                finally
                {
                    gate?.Release();
                }
            }
        }

        // One HttpClient per handler setting, for the process: no socket exhaustion, and DNS changes are seen as
        // pooled connections are recycled every two minutes.
        // The connect timeout is not part of the key (review: one handler per distinct timeout grew without bound); each
        // request carries it in ConnectTimeoutOption and the connect callback applies it to the connections it opens.
        internal static HttpClient ClientFor(bool verify, bool denyPrivate)
            => s_clients.GetOrAdd((verify, denyPrivate), static key =>
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    // Decompression is handled lazily in SendTransportCoreAsync (sending Accept-Encoding and
                    // decoding only when Content-Encoding is present), avoiding DecompressionHandler's per-request
                    // overhead on uncompressed responses while keeping Laravel's decode-by-default semantics.
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    // A proxy would connect to the target itself, out of the private-network guard's reach.
                    UseProxy = !key.DenyPrivate,
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        // Laravel's crypto_method: TLS 1.2 or later.
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    },
                };
                if (!key.Verify)
                    handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
                handler.ConnectCallback = key.DenyPrivate ? PrivateNetworkGuard.ConnectAsync : PrivateNetworkGuard.ConnectAnyAsync;
                return new HttpClient(handler, disposeHandler: true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            });
    }

    /// <summary>
    /// Refuses connections to loopback, private, link-local, carrier-grade NAT, multicast, broadcast, unspecified and
    /// documentation addresses, after DNS resolution and for every connection (each redirect hop), so a name that
    /// resolves (or re-resolves) to an internal address cannot be reached.
    /// </summary>
    internal static class PrivateNetworkGuard
    {
        /// <summary>The request option that carries <see cref="PendingRequest.ConnectTimeout(TimeSpan)"/> to the connect callback.</summary>
        public static readonly HttpRequestOptionsKey<TimeSpan> ConnectTimeoutOption = new("LaraNet.ConnectTimeout");

        internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

        /// <summary>Connects without the private-network check, within the request's connect timeout.</summary>
        public static ValueTask<Stream> ConnectAnyAsync(SocketsHttpConnectionContext context, CancellationToken ct)
            => WithConnectTimeout(context, ct, static async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            });

        public static ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
            => WithConnectTimeout(context, ct, ConnectGuardedAsync);

        private static async ValueTask<Stream> WithConnectTimeout(
            SocketsHttpConnectionContext context, CancellationToken ct, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect)
        {
            var timeout = context.InitialRequestMessage.Options.TryGetValue(ConnectTimeoutOption, out var configured)
                ? configured
                : DefaultConnectTimeout;
            if (timeout <= TimeSpan.Zero)
                return await connect(context, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                return await connect(context, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException(
                    $"Connection timed out after {(long)timeout.TotalMilliseconds} milliseconds to {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port}",
                    error);
            }
        }

        private static async ValueTask<Stream> ConnectGuardedAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            var host = context.DnsEndPoint.Host;
            IPAddress[] addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            var allowed = addresses.Where(static a => !IsPrivate(a)).ToArray();
            if (allowed.Length == 0)
                throw new HttpRequestException($"The address of {host} is in a private or reserved network, which this request may not reach.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                // The address connected to is checked again: ConnectAsync only uses the list above.
                if (socket.RemoteEndPoint is IPEndPoint remote && IsPrivate(remote.Address))
                    throw new HttpRequestException($"The address of {host} is in a private or reserved network, which this request may not reach.");
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public static bool IsPrivate(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.IPv6None))
                return true;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return b[0] switch
                {
                    0 or 10 or 127 => true,
                    100 => b[1] is >= 64 and <= 127,          // 100.64.0.0/10 carrier-grade NAT
                    169 => b[1] == 254,                       // link-local, cloud metadata
                    172 => b[1] is >= 16 and <= 31,
                    192 => (b[1] == 168) || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99),
                    198 => b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100),
                    203 => b[1] == 0 && b[2] == 113,
                    >= 224 => true,                           // multicast and reserved
                    _ => false,
                };
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal || address.IsIPv6Teredo)
                    return true;
                var b = address.GetAddressBytes();
                // 64:ff9b::/96 NAT64 and 2001:db8::/32 documentation.
                if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
                    return IsPrivate(new IPAddress(b.AsSpan(12, 4)));
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                    return true;
                // ::/96 IPv4-compatible (deprecated, but some stacks still route it to the embedded IPv4 address) and
                // ::ffff:0:0:0/96 IPv4-translated (RFC 2765) embed an IPv4 address in the last four bytes.
                if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
                    return IsPrivate(new IPAddress(b.AsSpan(12, 4)));
                if (b.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0 && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0)
                    return IsPrivate(new IPAddress(b.AsSpan(12, 4)));
                // 100::/64 discard-only.
                if (b[0] == 0x01 && b.AsSpan(1, 7).IndexOfAnyExcept((byte)0) < 0)
                    return true;
                // 2002::/16 6to4 embeds an IPv4 address.
                if (b[0] == 0x20 && b[1] == 0x02)
                    return IsPrivate(new IPAddress(b.AsSpan(2, 4)));
            }
            return false;
        }
    }

    /// <summary>Laravel's <c>Pool</c>: the requests of <see cref="HttpFactory.PoolAsync"/>.</summary>
    public sealed class Pool
    {
        private readonly HttpFactory _factory;

        internal Pool(HttpFactory factory) => _factory = factory;

        internal List<(string Key, Func<CancellationToken, Task<ClientResponse>> Send)> Entries { get; } = [];

        /// <summary><c>$pool-&gt;as('name')</c>: a request whose result is under <paramref name="key"/>; finish it with <c>Get</c>, <c>Post</c> ...</summary>
        public PendingRequest As(string key)
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            var request = _factory.Request();
            request.PoolSlot = (this, key);
            return request;
        }

        /// <summary>A request whose result is under the next index.</summary>
        public PendingRequest Request()
        {
            var request = _factory.Request();
            request.PoolSlot = (this, null);
            return request;
        }

        /// <summary><c>$pool-&gt;get($url, $query)</c>.</summary>
        public void Get(string url, object? query = null) => Request().Get(url, query);

        /// <summary><c>$pool-&gt;head($url, $query)</c>.</summary>
        public void Head(string url, object? query = null) => Request().Head(url, query);

        /// <summary><c>$pool-&gt;post($url, $data)</c>.</summary>
        public void Post(string url, object? data = null) => Request().Post(url, data);

        /// <summary><c>$pool-&gt;put($url, $data)</c>.</summary>
        public void Put(string url, object? data = null) => Request().Put(url, data);

        /// <summary><c>$pool-&gt;patch($url, $data)</c>.</summary>
        public void Patch(string url, object? data = null) => Request().Patch(url, data);

        /// <summary><c>$pool-&gt;delete($url, $data)</c>.</summary>
        public void Delete(string url, object? data = null) => Request().Delete(url, data);

        internal void Add(string? key, Func<CancellationToken, Task<ClientResponse>> send)
        {
            key ??= Entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (Entries.Any(e => e.Key == key))
                throw new InvalidOperationException($"The pool already has a request named '{key}'.");
            Entries.Add((key, send));
        }
    }

    /// <summary>The results of a pool, in the order the requests were added.</summary>
    public sealed class PoolResults : IReadOnlyList<KeyValuePair<string, ClientResponse?>>
    {
        internal readonly record struct Entry(string Key, ClientResponse? Response, Exception? Error);

        private readonly Entry[] _entries;

        internal PoolResults(Entry[] entries) => _entries = entries;

        /// <summary>The number of requests.</summary>
        public int Count => _entries.Length;

        /// <summary>The keys in order: indexes (<c>"0"</c>, <c>"1"</c> ...) or the names given.</summary>
        public IReadOnlyList<string> Keys => [.. _entries.Select(static e => e.Key)];

        /// <summary>The response at <paramref name="index"/>; throws the request's exception when it has no response.</summary>
        public ClientResponse this[int index] => Get(_entries[index]);

        /// <summary>The response named <paramref name="key"/>; throws the request's exception when it has no response.</summary>
        public ClientResponse this[string key] => Get(Find(key));

        KeyValuePair<string, ClientResponse?> IReadOnlyList<KeyValuePair<string, ClientResponse?>>.this[int index]
            => new(_entries[index].Key, _entries[index].Response);

        /// <summary>The exception of the request named <paramref name="key"/> (a <see cref="ConnectionException"/> for a failed connection), or null.</summary>
        public Exception? Exception(string key) => Find(key).Error;

        /// <summary>The exception of the request at <paramref name="index"/>, or null.</summary>
        public Exception? Exception(int index) => _entries[index].Error;

        /// <inheritdoc/>
        public IEnumerator<KeyValuePair<string, ClientResponse?>> GetEnumerator()
        {
            foreach (var entry in _entries)
                yield return new(entry.Key, entry.Response);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private Entry Find(string key)
        {
            foreach (var entry in _entries)
            {
                if (entry.Key == key)
                    return entry;
            }
            throw new KeyNotFoundException($"The pool has no request named '{key}'.");
        }

        private static ClientResponse Get(Entry entry)
        {
            if (entry.Response is { } response && entry.Error is null or RequestException)
                return response;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(entry.Error!);
            return null!;
        }
    }

    /// <summary>Registers the HTTP client.</summary>
    public static class HttpClientServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the <see cref="HttpFactory"/> singleton. Called again, it adds to the same options (named clients,
        /// global options and middleware).
        /// </summary>
        public static IServiceCollection AddHttp(this IServiceCollection services, Action<HttpClientOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            var options = services.LastOrDefault(static d => d.ServiceType == typeof(HttpClientOptions))?.ImplementationInstance as HttpClientOptions;
            if (options is null)
            {
                options = new HttpClientOptions();
                services.AddSingleton(options);
                services.AddSingleton(sp => new HttpFactory(sp.GetRequiredService<HttpClientOptions>(), sp));
            }
            configure?.Invoke(options);
            return services;
        }
    }

    internal static class HeaderNames
    {
        public static bool IsContentHeader(string name)
            => name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "Expires", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "Last-Modified", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "Allow", StringComparison.OrdinalIgnoreCase);

        internal static readonly System.Net.Http.Headers.MediaTypeHeaderValue ApplicationJson = new("application/json");
        internal static readonly System.Net.Http.Headers.MediaTypeWithQualityHeaderValue AcceptJson = new("application/json");

        public static void Add(HttpRequestMessage message, string name, string value, bool alreadyValidated = false)
        {
            // Every header is checked again here unless it came straight from PendingRequest's own validated setters
            // without callbacks or middleware, so nothing unchecked reaches TryAddWithoutValidation.
            if (!alreadyValidated)
                HeaderValidation.Check(name, value);
            if (IsContentHeader(name))
            {
                message.Content ??= new ByteArrayContent([]);
                if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(value, "application/json", StringComparison.Ordinal))
                    {
                        message.Content.Headers.ContentType = ApplicationJson;
                        return;
                    }
                    message.Content.Headers.Remove("Content-Type");
                    message.Content.Headers.TryAddWithoutValidation(name, value);
                    return;
                }
                message.Content.Headers.TryAddWithoutValidation(name, value);
                return;
            }
            message.Headers.TryAddWithoutValidation(name, value);
        }

        public static List<KeyValuePair<string, string>> ReadList(
            System.Net.Http.Headers.HttpResponseHeaders responseHeaders,
            System.Net.Http.Headers.HttpContentHeaders? contentHeaders,
            string? decompressedContentEncoding = null)
        {
            var capacity = responseHeaders.NonValidated.Count + (contentHeaders?.NonValidated.Count ?? 0);
            var list = new List<KeyValuePair<string, string>>(capacity);
            foreach (var header in responseHeaders.NonValidated)
            {
                foreach (var value in header.Value)
                    list.Add(new(header.Key, value));
            }
            if (contentHeaders is not null)
            {
                foreach (var header in contentHeaders.NonValidated)
                {
                    if (decompressedContentEncoding is not null
                        && (string.Equals(header.Key, "Content-Encoding", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    foreach (var value in header.Value)
                        list.Add(new(header.Key, value));
                }
                if (decompressedContentEncoding is { Length: > 0 })
                    list.Add(new("Content-Encoding", decompressedContentEncoding));
            }
            return list;
        }
    }

    /// <summary>
    /// Supplies timeout <see cref="CancellationToken"/>s without per-request <see cref="CancellationTokenSource"/>
    /// allocations or <c>TimerQueue</c> lock contention under concurrency.
    /// </summary>
    internal static class TimeoutTokenPool
    {
        private const long DefaultTimeoutMs = 30_000;
        private const long BucketWindowMs = 250;
        private const int MaxPooledCts = 64;

        private sealed class Bucket(long validUntilMs, CancellationTokenSource cts)
        {
            public readonly long ValidUntilMs = validUntilMs;
            public readonly CancellationTokenSource Cts = cts;
        }

        private static volatile Bucket? s_default30sBucket;
        private static readonly ConcurrentQueue<CancellationTokenSource> s_pool = new();
        private static int s_poolCount;

        public static CancellationToken GetDefault30sToken()
        {
            var now = Environment.TickCount64;
            var bucket = s_default30sBucket;
            if (bucket is not null && now < bucket.ValidUntilMs)
                return bucket.Cts.Token;
            return RotateDefault30sBucket(now, bucket);
        }

        private static CancellationToken RotateDefault30sBucket(long now, Bucket? previous)
        {
            // Cancels after 30,000 + BucketWindowMs so every request in this 250 ms window gets at least 30 s and at most 30.25 s.
            // Once the one-shot timer fires, TimerQueue drops its reference and the Bucket + CTS are collected normally.
            var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(DefaultTimeoutMs + BucketWindowMs));
            var next = new Bucket(now + BucketWindowMs, cts);
            var existing = Interlocked.CompareExchange(ref s_default30sBucket, next, previous);
            if (ReferenceEquals(existing, previous))
                return cts.Token;
            cts.Dispose();
            return existing is not null && now < existing.ValidUntilMs ? existing.Cts.Token : GetDefault30sToken();
        }

        public static CancellationTokenSource Rent(TimeSpan timeout)
        {
            if (s_pool.TryDequeue(out var cts))
            {
                Interlocked.Decrement(ref s_poolCount);
                try
                {
                    cts.CancelAfter(timeout);
                }
                catch
                {
                    cts.Dispose();
                    throw;
                }
                return cts;
            }
            return new CancellationTokenSource(timeout);
        }

        public static void Return(CancellationTokenSource cts)
        {
            if (cts.TryReset())
            {
                if (Interlocked.Increment(ref s_poolCount) <= MaxPooledCts)
                {
                    s_pool.Enqueue(cts);
                    return;
                }
                Interlocked.Decrement(ref s_poolCount);
            }
            cts.Dispose();
        }
    }
}

namespace LaraNet.Core.Http.Client.Events
{
    /// <summary>Laravel's <c>RequestSending</c>: a request is about to be sent (or answered by the fake).</summary>
    public sealed class RequestSending(ClientRequest request)
    {
        /// <summary>The request.</summary>
        public ClientRequest Request { get; } = request;
    }

    /// <summary>Laravel's <c>ResponseReceived</c>: a response arrived.</summary>
    public sealed class ResponseReceived(ClientRequest request, ClientResponse response)
    {
        /// <summary>The request.</summary>
        public ClientRequest Request { get; } = request;

        /// <summary>The response.</summary>
        public ClientResponse Response { get; } = response;
    }

    /// <summary>Laravel's <c>ConnectionFailed</c>: no response came.</summary>
    public sealed class ConnectionFailed(ClientRequest request, ConnectionException exception)
    {
        /// <summary>The request.</summary>
        public ClientRequest Request { get; } = request;

        /// <summary>The exception.</summary>
        public ConnectionException Exception { get; } = exception;
    }
}
