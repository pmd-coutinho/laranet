using System.Net.Sockets;
using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Logging;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 review: the <c>syslog</c>, <c>errorlog</c>, <c>stderr</c> and <c>custom</c> log drivers, each written through
/// and read back (the parity rows had no test).
/// </summary>
[Collection(ConsoleErrorCollection.Name)]
public sealed class LogDriversM25Tests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("laranet-m25-logdrv-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private LogManager Manager(Dictionary<string, object?> channels, string? appName = null, string? socket = null)
    {
        var config = new Dictionary<string, object?>
        {
            ["logging"] = new Dictionary<string, object?> { ["default"] = "main", ["channels"] = channels },
        };
        if (appName is not null)
            config["app"] = new Dictionary<string, object?> { ["name"] = appName };
        return new LogManager(new ConfigRepository(config), environment: "production", storagePath: _directory)
        {
            SyslogSocketPath = socket ?? "/dev/log",
        };
    }

    [Fact]
    public void SyslogSendsOneDatagramWithTheFacilitySeverityAndIdent()
    {
        if (OperatingSystem.IsWindows())
            return;
        var path = Path.Combine(_directory, "log.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.ReceiveTimeout = 5_000;

        using var manager = Manager(new()
        {
            ["main"] = new Dictionary<string, object?> { ["driver"] = "syslog", ["level"] = "info", ["facility"] = "LOG_LOCAL3" },
        }, appName: "My Shop", socket: path);
        manager.Channel().Debug("below the level");
        manager.Channel().Warning("Disk {pct} full", new Dictionary<string, object?> { ["pct"] = 91 });

        var buffer = new byte[4096];
        var read = listener.Receive(buffer);
        // LOG_LOCAL3 (152) + warning (4); the ident is Str::snake(app.name, '-'); the text is Laravel's default line
        // format (Laravel's prepareHandler sets it on the SyslogHandler), without the trailing newline.
        Assert.Matches($@"^<156>my-shop\[{Environment.ProcessId}\]: \[\d{{4}}-\d\d-\d\d \d\d:\d\d:\d\d\] production\.WARNING: Disk \{{pct\}} full \{{""pct"":91\}} $",
            Encoding.UTF8.GetString(buffer, 0, read));
        // The debug record was below the channel's level: nothing else arrived.
        listener.ReceiveTimeout = 200;
        Assert.Throws<SocketException>(() => listener.Receive(buffer));
    }

    [Fact]
    public void SyslogWithoutASocketDropsRecordsInsteadOfFailing()
    {
        using var manager = Manager(new()
        {
            ["main"] = new Dictionary<string, object?> { ["driver"] = "syslog" },
        }, socket: Path.Combine(_directory, "missing.sock"));
        manager.Channel().Error("nowhere to go");
    }

    [Theory]
    [InlineData("errorlog")]
    [InlineData("stderr")]
    public void ErrorlogAndStderrWriteLaravelsLineToStandardError(string channel)
    {
        var captured = new StringWriter();
        var previous = System.Console.Error;
        System.Console.SetError(captured);
        try
        {
            using var manager = Manager(new()
            {
                ["errorlog"] = new Dictionary<string, object?> { ["driver"] = "errorlog", ["level"] = "debug" },
                // Laravel 12's config/logging.php stderr channel.
                ["stderr"] = new Dictionary<string, object?>
                {
                    ["driver"] = "monolog", ["level"] = "debug", ["handler"] = "Monolog\\Handler\\StreamHandler",
                    ["handler_with"] = new Dictionary<string, object?> { ["stream"] = "php://stderr" },
                },
            });
            manager.Channel(channel).Error("Payment failed", new Dictionary<string, object?> { ["order"] = 42 });
        }
        finally
        {
            System.Console.SetError(previous);
        }
        Assert.Matches(@"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\] production\.ERROR: Payment failed \{""order"":42\} \n$", captured.ToString());
    }

    private sealed class Capture(string tag) : ILogHandler
    {
        public List<string> Lines { get; } = [];

        public LogSeverity Level => LogSeverity.Debug;

        public void Write(LogRecord record) => Lines.Add($"{tag}:{record.Level}:{record.Message}");
    }

    [Fact]
    public void ACustomChannelIsBuiltByTheFactoryItsViaNames()
    {
        var capture = new Capture("audit");
        IReadOnlyDictionary<string, object?>? seen = null;
        using var manager = Manager(new()
        {
            ["main"] = new Dictionary<string, object?> { ["driver"] = "custom", ["via"] = "audit-log", ["level"] = "debug", ["bucket"] = "b1" },
            ["unknown"] = new Dictionary<string, object?> { ["driver"] = "custom", ["via"] = "not-registered" },
            ["emergency"] = new Dictionary<string, object?> { ["path"] = Path.Combine(_directory, "emergency.log") },
        });
        manager.Extend("audit-log", config =>
        {
            seen = config;
            return [capture];
        });

        manager.Channel().Notice("signed in");
        Assert.Equal(["audit:Notice:signed in"], capture.Lines);
        // The factory gets the channel's whole configuration, as Laravel's 'via' class's __invoke($config) does.
        Assert.Equal("b1", seen!["bucket"]);

        // A custom channel whose factory is not registered cannot be built: the emergency logger takes the record.
        manager.Channel("unknown").Error("lost?");
        Assert.Contains("ERROR: lost?", File.ReadAllText(Path.Combine(_directory, "emergency.log")), StringComparison.Ordinal);
    }
}

/// <summary>Tests that replace <see cref="System.Console.Error"/> run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleErrorCollection
{
    public const string Name = "Console.Error";
}
