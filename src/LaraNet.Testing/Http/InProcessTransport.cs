using System.IO.Pipelines;
using System.Net;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace LaraNet.Testing.Http;

/// <summary>
/// Runs one request through an application's kernel in memory, with no socket: the same <c>IHttpKernel.HandleAsync</c>
/// that Kestrel's <c>FrameworkHttpApplication</c> calls, over an <see cref="HttpContext"/> whose features behave like
/// Kestrel's where the framework can tell. Only <c>Date</c> and <c>Server</c>, which Kestrel adds on the wire, are
/// missing. What Kestrel enforces, this enforces the same way, so a test cannot pass here and fail in production:
/// <list type="bullet">
/// <item>Synchronous body I/O is disallowed (<c>IHttpBodyControlFeature.AllowSynchronousIO</c> is false, and the app
/// may turn it on per request): a synchronous read, write or flush throws Kestrel's <c>InvalidOperationException</c>.</item>
/// <item>Response header names and values must be ASCII with no control characters (Kestrel's default, with no
/// <c>ResponseHeaderEncodingSelector</c>): setting one throws Kestrel's <c>InvalidOperationException</c>. Headers are
/// read-only once the response has started.</item>
/// <item>A body written for a 204, 205 or 304 response throws (after the response starts, as Kestrel starts it first);
/// a body longer than the <c>Content-Length</c> the app set throws, before the response starts. Starting a 204 with a
/// <c>Content-Length</c>, a 205 with a non-zero one, or a bodiless response with <c>Transfer-Encoding</c> throws Kestrel's
/// exception, and when the application has already returned, the exchange fails: Kestrel closes the connection. A body shorter than it fails the exchange: Kestrel would answer 500, or abort the connection.</item>
/// <item>The request path has its percent-escapes decoded (except <c>%2F</c>) and its dot segments removed.</item>
/// <item>A request Kestrel answers with 400, 414 or 431 before the application sees it is refused: a target with a
/// <c>#</c>, a space or non-ASCII text, a request line over 8 KB, headers over 32 KB or over 100 of them
/// (<see cref="KestrelRequestLimits"/>).</item>
/// <item>The request body size limit, <c>CanHaveBody</c>, HEAD with no body, <c>OnStarting</c> and <c>OnCompleted</c>,
/// and HTTP/1.1 framing (<c>Content-Length: 0</c> for an empty response, <c>Transfer-Encoding: chunked</c> for a
/// body written without a length).</item>
/// <item>A request header Kestrel answers with 400 is refused: a name that is not visible ASCII (or has a colon), a
/// value with NUL, CR or LF. Other values reach the application as Kestrel gives them: decoded as UTF-8 (so other
/// control characters and non-ASCII text pass), with the spaces and tabs around them trimmed.</item>
/// <item>An exception that escapes the application before the response starts gives Kestrel's bare 500 (no headers but
/// <c>Content-Length: 0</c>); the exception is kept for the assertion messages. Once the response has started, setting
/// the status, reason phrase or a header throws Kestrel's exception, and an exception that escapes the application
/// fails the exchange: Kestrel can no longer answer 500, and ends the response where it is.</item>
/// </list>
/// </summary>
internal static class InProcessTransport
{
    /// <summary>Kestrel's default <c>MaxRequestBodySize</c>.</summary>
    internal const long DefaultMaxRequestBodySize = 30_000_000;

    internal sealed record Outgoing(string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

    internal sealed record Exchange(
        int StatusCode,
        string? ReasonPhrase,
        IReadOnlyList<KeyValuePair<string, string>> Headers,
        byte[] Body,
        Request Request,
        Response? Response,
        Exception? Unhandled = null);

    public static async Task<Exchange> SendAsync(IHttpKernel kernel, Outgoing outgoing, Action<Request> prepare, CancellationToken ct)
    {
        var sentHeaders = outgoing.Headers;
        if ((outgoing.Body.Length > 0 || !IsBodylessMethod(outgoing.Method)) &&
            !sentHeaders.Any(static h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            sentHeaders = [.. sentHeaders, new("Content-Length", outgoing.Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        KestrelRequestLimits.Check(outgoing.Method, outgoing.Target, sentHeaders);
        var (path, query) = SplitTarget(outgoing.Target);
        var requestHeaders = new HeaderDictionary();
        foreach (var (name, value) in outgoing.Headers)
        {
            if (!KestrelHeaders.IsValidRequestHeader(name, value))
                throw new ArgumentException($"Kestrel answers 400 Bad Request (\"Malformed request: invalid headers.\") to the request header [{name}: {value}]: a name must be visible ASCII with no colon, and a value cannot hold NUL, CR or LF.", nameof(outgoing));
            requestHeaders.Append(name, KestrelHeaders.AsReceived(value));
        }
        if (outgoing.Body.Length > 0 || !IsBodylessMethod(outgoing.Method))
            requestHeaders.ContentLength = outgoing.Body.Length;

        var bodyControl = new BodyControl();
        var body = new SizeLimitedStream(new MemoryStream(outgoing.Body, writable: false), outgoing.Body.Length, bodyControl);
        var requestFeature = new HttpRequestFeature
        {
            Protocol = "HTTP/1.1",
            Scheme = "http",
            Method = outgoing.Method,
            PathBase = string.Empty,
            Path = DecodePath(path),
            QueryString = query,
            RawTarget = outgoing.Target,
            Headers = requestHeaders,
            Body = body,
        };

        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var response = new ResponseFeatures(outgoing.Method == "HEAD", bodyControl);
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(outgoing.Body.Length > 0));
        features.Set<IHttpBodyControlFeature>(bodyControl);
        features.Set<IHttpMaxRequestBodySizeFeature>(body);
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(response);
        features.Set<IHttpRequestLifetimeFeature>(new Lifetime(aborted));
        var connectionId = NextConnectionId();
        // Kestrel's trace identifier: the connection ID and the request's number on it.
        features.Set<IHttpRequestIdentifierFeature>(new HttpRequestIdentifierFeature { TraceIdentifier = connectionId + ":00000001" });
        features.Set<IHttpConnectionFeature>(new HttpConnectionFeature
        {
            ConnectionId = connectionId,
            RemoteIpAddress = IPAddress.Loopback,
            RemotePort = 50_000,
            LocalIpAddress = IPAddress.Loopback,
            LocalPort = 80,
        });

        var context = new DefaultHttpContext(features);
        var request = new Request(context.Request, aborted.Token);
        prepare(request);

        Response? laraResponse = null;
        Exception? unhandled = null;
        try
        {
            laraResponse = await kernel.HandleAsync(request, aborted.Token, context.Response).ConfigureAwait(false);
            try
            {
                await response.CompleteAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException e) when (!response.HasStarted)
            {
                // The application finished, and its response cannot start: Kestrel logs this and closes the
                // connection without answering at all.
                throw new InvalidOperationException($"The response cannot be sent, so Kestrel would close the connection without answering: {e.Message}", e);
            }
            response.VerifyContentLength(outgoing.Method);
        }
        catch (Exception e) when (!response.HasStarted && e is not OperationCanceledException && laraResponse is null)
        {
            // Kestrel's answer to an exception that escapes the application before the response starts: it logs it,
            // drops the headers the application set and sends 500 with an empty body. The test sees that 500, and the
            // exception in the assertion's message.
            unhandled = e;
            response.ResetToError();
        }
        catch (Exception e) when (response.HasStarted && e is not OperationCanceledException && laraResponse is null)
        {
            // Kestrel cannot answer 500 once the status line is sent: it logs the exception and ends the response
            // where it is, closing the connection. The client gets a truncated or misleading response, so the test fails.
            throw new InvalidOperationException(response.AfterStartFailure(e), e);
        }
        finally
        {
            await response.RunCompletedAsync().ConfigureAwait(false);
        }

        return new Exchange(
            response.StatusCode,
            response.ReasonPhrase,
            response.WireHeaders(),
            response.Bytes(),
            request,
            laraResponse,
            unhandled);
    }

    private const string Base32 = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private static long _lastConnectionId = DateTime.UtcNow.Ticks;

    /// <summary>A connection ID in Kestrel's format: thirteen base-32 characters from a counter seeded with the time.</summary>
    private static string NextConnectionId()
    {
        var id = Interlocked.Increment(ref _lastConnectionId);
        return string.Create(13, id, static (buffer, value) =>
        {
            for (var i = 12; i >= 0; i--)
            {
                buffer[i] = Base32[(int)(value & 31)];
                value >>= 5;
            }
        });
    }

    private static bool IsBodylessMethod(string method) => method is "GET" or "HEAD" or "DELETE" or "OPTIONS" or "TRACE";

    internal static (string Path, string Query) SplitTarget(string target)
    {
        var hash = target.IndexOf('#');
        if (hash >= 0)
            target = target[..hash];
        var q = target.IndexOf('?');
        return q < 0 ? (target, string.Empty) : (target[..q], target[q..]);
    }

    /// <summary>
    /// Kestrel's path decoding: percent-escapes are decoded, except <c>%2F</c>, which stays encoded, and then dot
    /// segments are removed (RFC 3986 5.2.4, as Kestrel's <c>PathNormalizer</c> does): <c>/api/../health</c> is
    /// <c>/health</c>, and so is <c>/api/%2E%2E/health</c>.
    /// </summary>
    internal static string DecodePath(string path)
    {
        if (path.Length == 0)
            return "/";
        if (path.Contains('%'))
        {
            var parts = path.Split(["%2F", "%2f"], StringSplitOptions.None);
            for (var i = 0; i < parts.Length; i++)
                parts[i] = Uri.UnescapeDataString(parts[i]);
            path = string.Join("%2F", parts);
        }
        return path.Contains('.') ? RemoveDotSegments(path) : path;
    }

    /// <summary>RFC 3986 5.2.4 on an absolute path: <c>.</c> segments are dropped, and <c>..</c> drops the segment before it.</summary>
    internal static string RemoveDotSegments(string path)
    {
        var input = path.Split('/');
        var output = new List<string>(input.Length);
        for (var i = 1; i < input.Length; i++)
        {
            var segment = input[i];
            var last = i == input.Length - 1;
            if (segment == ".")
            {
                if (last)
                    output.Add(string.Empty);
                continue;
            }
            if (segment == "..")
            {
                if (output.Count > 0)
                    output.RemoveAt(output.Count - 1);
                if (last)
                    output.Add(string.Empty);
                continue;
            }
            output.Add(segment);
        }
        return "/" + string.Join("/", output);
    }

    /// <summary>Kestrel's <c>IHttpBodyControlFeature</c>: synchronous I/O is off unless the app turns it on.</summary>
    private sealed class BodyControl : IHttpBodyControlFeature
    {
        public bool AllowSynchronousIO { get; set; }
    }

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    private sealed class Lifetime(CancellationTokenSource source) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; } = source.Token;

        public void Abort() => source.Cancel();
    }

    /// <summary>The request body with Kestrel's size limit: reading past it throws a 413 <see cref="BadHttpRequestException"/>.</summary>
    private sealed class SizeLimitedStream(Stream inner, long contentLength, IHttpBodyControlFeature control) : Stream, IHttpMaxRequestBodySizeFeature
    {
        private long _read;
        private bool _started;

        public bool IsReadOnly => _started;

        public long? MaxRequestBodySize { get; set; } = DefaultMaxRequestBodySize;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!control.AllowSynchronousIO)
                throw new InvalidOperationException(KestrelHeaders.SynchronousReadsDisallowed);
            Start();
            var n = inner.Read(buffer);
            Count(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Start();
            var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count(n);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Start()
        {
            _started = true;
            if (MaxRequestBodySize is { } max && contentLength > max)
                throw TooLarge();
        }

        private void Count(int n)
        {
            _read += n;
            if (MaxRequestBodySize is { } max && _read > max)
                throw TooLarge();
        }

        private static BadHttpRequestException TooLarge() => new("Request body too large.", StatusCodes.Status413PayloadTooLarge);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The response side: status, headers, body and the start and completion callbacks.</summary>
    private sealed class ResponseFeatures : IHttpResponseFeature, IHttpResponseBodyFeature
    {
        private readonly bool _head;
        private readonly MemoryStream _buffer = new();
        private readonly StartingStream _stream;
        private readonly PipeWriter _writer;
        private readonly HeaderDictionary _inner = new();
        private readonly KestrelResponseHeaders _headers;
        private List<(Func<object, Task> Callback, object State)>? _onStarting;
        private List<(Func<object, Task> Callback, object State)>? _onCompleted;
        private readonly IHttpBodyControlFeature _control;
        private bool _wroteBody;
        private long _written;

        public ResponseFeatures(bool head, IHttpBodyControlFeature control)
        {
            _head = head;
            _control = control;
            _headers = new KestrelResponseHeaders(_inner);
            _stream = new StartingStream(this, _buffer);
            _writer = PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true));
        }

        private int _statusCode = 200;
        private string? _reasonPhrase;
        private bool _onStartingRan;

        public int StatusCode
        {
            get => _statusCode;
            set
            {
                if (HasStarted)
                    throw new InvalidOperationException(KestrelHeaders.ReadOnlyAfterResponseStarted(nameof(StatusCode)));
                _statusCode = value;
            }
        }

        public string? ReasonPhrase
        {
            get => _reasonPhrase;
            set
            {
                if (HasStarted)
                    throw new InvalidOperationException(KestrelHeaders.ReadOnlyAfterResponseStarted(nameof(ReasonPhrase)));
                _reasonPhrase = value;
            }
        }
        public IHeaderDictionary Headers { get => _headers; set => throw new NotSupportedException("The in-process response keeps its header dictionary."); }
        public Stream Body { get => _stream; set => throw new NotSupportedException("The in-process response keeps its body stream."); }
        public bool HasStarted { get; private set; }

        public Stream Stream => _stream;
        public PipeWriter Writer => _writer;

        public void OnStarting(Func<object, Task> callback, object state)
        {
            if (HasStarted)
                throw new InvalidOperationException("The response has already started.");
            (_onStarting ??= []).Add((callback, state));
        }

        public void OnCompleted(Func<object, Task> callback, object state) => (_onCompleted ??= []).Add((callback, state));

        public void DisableBuffering()
        {
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => EnsureStartedAsync(0);

        public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            await EnsureStartedAsync(0).ConfigureAwait(false);
            await using var file = File.OpenRead(path);
            file.Seek(offset, SeekOrigin.Begin);
            if (count is { } length)
            {
                var bytes = new byte[length];
                await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await file.CopyToAsync(_stream, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task CompleteAsync()
        {
            await _writer.FlushAsync().ConfigureAwait(false);
            await EnsureStartedAsync(0).ConfigureAwait(false);
            await _writer.CompleteAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Starts the response before a write of <paramref name="firstWrite"/> bytes, in Kestrel's order
        /// (<c>InitializeResponseAsync</c>): the <c>OnStarting</c> callbacks (once, in reverse order of registration),
        /// then the <c>Content-Length</c> check of the first write, which leaves the response unstarted when it throws,
        /// then the start, which freezes the status and headers.
        /// </summary>
        internal async Task EnsureStartedAsync(int firstWrite)
        {
            if (HasStarted)
                return;
            if (!_onStartingRan)
            {
                _onStartingRan = true;
                if (_onStarting is { } callbacks)
                {
                    for (var i = callbacks.Count - 1; i >= 0; i--)
                        await callbacks[i].Callback(callbacks[i].State).ConfigureAwait(false);
                }
            }
            CheckLength(firstWrite);
            CheckFraming();
            HasStarted = true;
            _inner.IsReadOnly = true;
        }

        /// <summary>
        /// Kestrel's <c>CreateResponseHeaders</c> checks, made as the response starts (which it then does not): no
        /// <c>Transfer-Encoding</c> on a response that has no body, no <c>Content-Length</c> on a 204, and no non-zero
        /// <c>Content-Length</c> on a 205.
        /// </summary>
        private void CheckFraming()
        {
            var bodiless = StatusCode is 204 or 205 or 304 || StatusCode < 200;
            if (bodiless && _inner.ContainsKey("Transfer-Encoding"))
                throw new InvalidOperationException($"Setting the header Transfer-Encoding is not allowed on responses with status code {StatusCode}.");
            if (StatusCode == 204 && _inner.ContentLength is not null)
                throw new InvalidOperationException("Setting the header Content-Length is not allowed on responses with status code 204.");
            if (StatusCode == 205 && _inner.ContentLength is > 0)
                throw new InvalidOperationException("Responses with status code 205 cannot have a non-zero Content-Length value.");
        }

        internal bool AllowSynchronousIO => _control.AllowSynchronousIO;

        /// <summary>Kestrel's <c>SetErrorResponseHeaders(500)</c>: no headers but <c>Content-Length: 0</c>, no body.</summary>
        internal void ResetToError()
        {
            _inner.Clear();
            _statusCode = 500;
            _reasonPhrase = null;
            _buffer.SetLength(0);
            _written = 0;
            _wroteBody = false;
            _inner.ContentLength = 0;
            HasStarted = true;
            _inner.IsReadOnly = true;
        }

        private void CheckLength(int count)
        {
            if (!_head && count > 0 && _inner.ContentLength is { } length && _written + count > length)
                throw new InvalidOperationException($"Response Content-Length mismatch: too many bytes written ({_written + count} of {length}).");
        }

        /// <summary>
        /// Kestrel's checks on a body write, in its order: the start (with the length check of a first write), then no
        /// more than <c>Content-Length</c>, then no body for a 204, 205 or 304.
        /// </summary>
        internal async ValueTask BodyWritingAsync(int count)
        {
            if (!HasStarted)
                await EnsureStartedAsync(count).ConfigureAwait(false);
            else
                CheckLength(count);
            if (count == 0)
                return;
            // Kestrel starts a 204, 205 or 304 response, then refuses its body (a HEAD response drops the body instead).
            if (!_head && StatusCode is 204 or 205 or 304)
                throw new InvalidOperationException($"Writing to the response body is invalid for responses with status code {StatusCode}.");
            _written += count;
            _wroteBody = true;
        }

        /// <summary>
        /// Kestrel's end-of-response check: a body shorter than the <c>Content-Length</c> the app set makes Kestrel answer
        /// 500 (when nothing was sent yet) or abort the connection. A client never sees the app's response, so the
        /// exchange fails here.
        /// </summary>
        internal void VerifyContentLength(string method)
        {
            if (method == "HEAD" || StatusCode == 304 || _inner.ContainsKey("Transfer-Encoding") || _inner.ContentLength is not { } length || _written >= length)
                return;
            throw new InvalidOperationException(
                $"Response Content-Length mismatch: too few bytes written ({_written} of {length}). Kestrel would " +
                (_written == 0 ? "answer 500 instead of this response." : "abort the connection after sending part of this response."));
        }

        /// <summary>
        /// The message for an exception that escaped the application after the response started (review N3). The usual
        /// cause is a route that wrote to the raw response, which started it, and then returned a response (or threw, and
        /// the kernel's error response) that can no longer be applied; the kernel's exception then only says that the
        /// status cannot be set. So the message leads with what the client actually gets.
        /// </summary>
        internal string AfterStartFailure(Exception e)
        {
            var written = _written;
            var applied = e is InvalidOperationException && e.Message == KestrelHeaders.ReadOnlyAfterResponseStarted(nameof(StatusCode))
                ? " The application wrote to the raw response, which started it, and then returned a response (or threw, and the kernel " +
                  "built an error response) that cannot be applied to a started response."
                : string.Empty;
            var cause = $"{e.GetType().Name}: {e.Message}";
            if (!_head && _inner.ContentLength is { } length && written < length)
                return $"Response Content-Length mismatch: too few bytes written ({written} of {length}). The response started with " +
                    $"status {StatusCode} and Content-Length {length}, and the application wrote only {written} bytes.{applied} Kestrel " +
                    $"sends those bytes and closes the connection, so the client gets a cut-off response. Then: {cause}";
            return $"The application threw after the response started (status {StatusCode}, {written} body bytes written).{applied} " +
                $"Kestrel would log this exception and end the response there, closing the connection: {cause}";
        }

        internal async Task RunCompletedAsync()
        {
            if (_onCompleted is not { } callbacks)
                return;
            for (var i = callbacks.Count - 1; i >= 0; i--)
                await callbacks[i].Callback(callbacks[i].State).ConfigureAwait(false);
        }

        internal byte[] Bytes() => _head ? [] : _buffer.ToArray();

        /// <summary>The headers as Kestrel would send them for HTTP/1.1, without <c>Date</c> and <c>Server</c>.</summary>
        internal IReadOnlyList<KeyValuePair<string, string>> WireHeaders()
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var (name, values) in _headers)
            {
                foreach (var value in values)
                    list.Add(new(name, value ?? string.Empty));
            }
            var bodyAllowed = StatusCode is not (204 or 304) && StatusCode >= 200;
            if (bodyAllowed && !_headers.ContainsKey("Content-Length") && !_headers.ContainsKey("Transfer-Encoding"))
            {
                if (_wroteBody)
                    list.Add(new("Transfer-Encoding", "chunked"));
                else if (!_head)
                    list.Add(new("Content-Length", "0"));
            }
            return list;
        }
    }

    /// <summary>The response body: the first write starts the response, as on Kestrel.</summary>
    private sealed class StartingStream(ResponseFeatures response, MemoryStream buffer) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer1, int offset, int count) => Write(buffer1.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> span)
        {
            if (!response.AllowSynchronousIO)
                throw new InvalidOperationException(KestrelHeaders.SynchronousWritesDisallowed);
            response.BodyWritingAsync(span.Length).AsTask().GetAwaiter().GetResult();
            buffer.Write(span);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken = default)
        {
            await response.BodyWritingAsync(memory.Length).ConfigureAwait(false);
            buffer.Write(memory.Span);
        }

        public override Task WriteAsync(byte[] buffer1, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer1.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
            // Kestrel's HttpResponseStream.Flush checks AllowSynchronousIO too (a StreamWriter disposed synchronously).
            if (!response.AllowSynchronousIO)
                throw new InvalidOperationException(KestrelHeaders.SynchronousWritesDisallowed);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer1, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
