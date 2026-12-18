using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// A Kestrel server on 127.0.0.1 and a free port (<see cref="TestPorts.Free"/>) for the M24 HTTP client tests, plain or
/// with a self-signed certificate. Each request is handed to the test's handler and recorded.
/// </summary>
internal sealed class M24TestServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<(string Method, string PathAndQuery, IHeaderDictionary Headers, byte[] Body)> _requests = [];

    private M24TestServer(WebApplication app, int port, bool tls)
    {
        _app = app;
        Port = port;
        BaseUrl = $"{(tls ? "https" : "http")}://127.0.0.1:{port}";
    }

    public int Port { get; }

    public string BaseUrl { get; }

    public IReadOnlyList<(string Method, string PathAndQuery, IHeaderDictionary Headers, byte[] Body)> Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    public string Url(string path) => BaseUrl + path;

    public static async Task<M24TestServer> StartAsync(Func<HttpContext, Task> handler, bool tls = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = TestPorts.Free();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen =>
            {
                if (tls)
                    listen.UseHttps(SelfSigned());
            }));
            var app = builder.Build();
            M24TestServer? server = null;
            app.Run(async context =>
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body);
                lock (server!._requests)
                    server._requests.Add((context.Request.Method, context.Request.Path + context.Request.QueryString, new HeaderDictionary(context.Request.Headers.ToDictionary()), body.ToArray()));
                context.Request.Body = new MemoryStream(body.ToArray());
                await handler(context);
            });
            server = new M24TestServer(app, port, tls);
            try
            {
                await app.StartAsync();
                return server;
            }
            catch (IOException) when (attempt < 5)
            {
                await app.DisposeAsync();
            }
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
