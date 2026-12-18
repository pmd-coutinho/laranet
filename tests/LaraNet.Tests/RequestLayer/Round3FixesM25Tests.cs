using System.Net.Sockets;
using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Logging;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 round 3: the session file's <c>secure</c> and <c>same_site</c>, syslog's recovery, and the HMR time limits. Each
/// failed before the fix (see the fix report).
/// </summary>
public sealed class Round3FixesM25Tests(ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("laranet-m25-r3-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static WebOptions Apply(Action<WebOptions>? code, Dictionary<string, object?> session, bool configFirst)
    {
        var services = new ServiceCollection();
        var config = new ConfigRepository(new Dictionary<string, object?> { ["session"] = session });
        if (configFirst)
            services.AddSingleton(config);
        services.AddWeb(o => code?.Invoke(o));
        if (!configFirst)
            services.AddSingleton(config);
        SessionConfig.Apply(services);
        return services.BuildServiceProvider().GetRequiredService<WebOptions>();
    }

    // ---- R1: PHP's (bool) ------------------------------------------------------------------------------------------

    public static TheoryData<string, object?, string> SecureCases()
    {
        var data = new TheoryData<string, object?, string>();
        foreach (var code in new[] { "default", "Always", "None" })
        {
            // Symfony's Cookie casts 'secure' with (bool): true, a non-zero number and any string but "" and "0".
            foreach (var file in new object?[] { null, true, false, "true", 1L, 0L, 2.5, 0.0, "1", "on", "yes", "ON", "0", "", " ", "false" })
            {
                var phpTrue = file is true or 1L or 2.5 or "true" or "1" or "on" or "yes" or "ON" or " " or "false";
                data.Add(code, file, code == "Always" || phpTrue ? "Always" : code == "None" ? "None" : "SameAsRequest");
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SecureCases))]
    public void TheSessionFilesSecureFollowsPhpTruthinessAndNeverLowersCode(string code, object? file, string expected)
    {
        foreach (var configFirst in new[] { true, false })
        {
            var web = Apply(o =>
            {
                if (code == "Always")
                    o.SecureCookies = CookieSecurePolicy.Always;
                if (code == "None")
                    o.SecureCookies = CookieSecurePolicy.None;
            }, new() { ["driver"] = "cookie", ["secure"] = file }, configFirst);
            Assert.Equal(expected, web.SecureCookies.ToString());
        }
    }

    [Theory]
    [InlineData("1", "Always")]
    [InlineData("on", "Always")]
    [InlineData("yes", "Always")]
    [InlineData("true", "Always")]
    [InlineData("(true)", "Always")]
    [InlineData("0", "SameAsRequest")]
    [InlineData("false", "SameAsRequest")]
    [InlineData("(false)", "SameAsRequest")]
    [InlineData("", "SameAsRequest")]
    [InlineData("null", "SameAsRequest")]
    public void SessionSecureCookieFromTheEnvironmentMakesCookiesSecureAsInLaravel(string value, string expected)
    {
        // config/session.php: 'secure' => env('SESSION_SECURE_COOKIE'), read through env().
        using var _ = Env.UseStore(new InMemoryEnvironmentStore([new("SESSION_SECURE_COOKIE", value)]));
        var web = Apply(null, new() { ["driver"] = "cookie", ["secure"] = Env.Get("SESSION_SECURE_COOKIE") }, configFirst: true);
        Assert.Equal(expected, web.SecureCookies.ToString());
    }

    // ---- N2: an explicit SameSite in code is never loosened ---------------------------------------------------------

    [Theory]
    [InlineData("default", "strict", "Strict")]
    [InlineData("default", "none", "None")]
    [InlineData("default", null, "Lax")]
    [InlineData("Strict", "lax", "Strict")]
    [InlineData("Strict", "none", "Strict")]
    [InlineData("None", "lax", "Lax")]
    [InlineData("None", "strict", "Strict")]
    [InlineData("Lax", "none", "Lax")]
    [InlineData("Lax", "strict", "Strict")]
    public void TheSessionFileNeverLoosensASameSiteSetInCode(string code, string? file, string expected)
    {
        foreach (var configFirst in new[] { true, false })
        {
            var web = Apply(o =>
            {
                if (code != "default")
                    o.SameSite = Enum.Parse<SameSiteMode>(code);
            }, new() { ["driver"] = "cookie", ["same_site"] = file }, configFirst);
            Assert.Equal(expected, web.SameSite.ToString());
        }
    }

    // ---- R2: syslog reconnects ---------------------------------------------------------------------------------------

    private LogManager Syslog(string socket) => new(new ConfigRepository(new Dictionary<string, object?>
    {
        ["logging"] = new Dictionary<string, object?>
        {
            ["default"] = "main",
            ["channels"] = new Dictionary<string, object?> { ["main"] = new Dictionary<string, object?> { ["driver"] = "syslog" } },
        },
    }), environment: "production", storagePath: _directory) { SyslogSocketPath = socket };

    private static Socket Listen(string path)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        return listener;
    }

    private static List<string> ReceiveAll(Socket listener, int timeoutMs)
    {
        listener.ReceiveTimeout = timeoutMs;
        var buffer = new byte[2_000_000];
        var received = new List<string>();
        try
        {
            while (true)
                received.Add(Encoding.UTF8.GetString(buffer, 0, listener.Receive(buffer)));
        }
        catch (SocketException)
        {
        }
        return received;
    }

    [Fact]
    public void ARecordTheSocketTakesIsSentWholeWhateverItsSize()
    {
        var path = Path.Combine(_directory, "w.sock");
        using var listener = Listen(path);
        using var manager = Syslog(path);
        // 8 KiB is no limit: a 50 kB record (an exception with its trace) arrives with its end.
        manager.Channel().Error("big " + new string('x', 50_000) + " THE-END");
        manager.Channel().Error("12 kB " + new string('y', 12_000) + " THE-END");
        var received = ReceiveAll(listener, 1_000);
        Assert.Equal(2, received.Count);
        Assert.EndsWith("THE-END", received[0].TrimEnd(), StringComparison.Ordinal);
        Assert.True(received[0].Length > 50_000);
        Assert.EndsWith("THE-END", received[1].TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOversizedSyslogRecordIsTruncatedAndTheChannelKeepsWriting()
    {
        var path = Path.Combine(_directory, "a.sock");
        using var listener = Listen(path);
        using var manager = Syslog(path);
        manager.Channel().Error("huge " + new string('x', 1_000_000));
        manager.Channel().Error("after the huge one");
        var received = ReceiveAll(listener, 1_000);
        output.WriteLine(string.Join(" | ", received.Select(static r => r.Length > 60 ? r[..60] + "…" + r.Length : r)));
        Assert.Equal(2, received.Count);
        Assert.StartsWith("<11>", received[0], StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(received[0]) < 1_000_000);
        Assert.True(Encoding.UTF8.GetByteCount(received[0]) >= SyslogLogHandler.MaxDatagramBytes);
        Assert.Contains("huge xxx", received[0], StringComparison.Ordinal);
        Assert.Contains("after the huge one", received[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ATruncatedSyslogRecordNeverEndsInHalfACharacter()
    {
        var path = Path.Combine(_directory, "u.sock");
        using var listener = Listen(path);
        using var manager = Syslog(path);
        manager.Channel().Error(new string('é', 800_000));
        var received = ReceiveAll(listener, 1_000);
        Assert.Single(received);
        Assert.DoesNotContain('�', received[0]);
    }

    [Fact]
    public void ASyslogRestartDoesNotTurnTheChannelOff()
    {
        var path = Path.Combine(_directory, "b.sock");
        var first = Listen(path);
        using var manager = Syslog(path);
        manager.Channel().Error("before the restart");
        first.Dispose();
        File.Delete(path);
        manager.Channel().Error("while syslog is down");
        using var second = Listen(path);
        manager.Channel().Error("after the restart");
        var received = ReceiveAll(second, 1_000);
        Assert.Single(received);
        Assert.Contains("after the restart", received[0], StringComparison.Ordinal);
    }
}
