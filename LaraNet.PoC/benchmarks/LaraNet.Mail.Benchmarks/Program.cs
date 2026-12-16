using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BdnJob = BenchmarkDotNet.Jobs.Job;
using BenchmarkDotNet.Running;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Queue.Redis;
using MailBench;
using LaraNet.Mail.Benchmarks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

var config = ManualConfig.Create(DefaultConfig.Instance)
    .AddJob(BdnJob.Default.WithWarmupCount(3).WithIterationCount(10).WithLaunchCount(1))
    .WithOptions(ConfigOptions.JoinSummary);
BenchmarkSwitcher.FromAssembly(typeof(MailBenchmarks).Assembly).Run(args, config);

namespace MailBench
{
    public sealed record Shipment(int OrderId, string Customer, string Url, IReadOnlyList<string> Items);

    /// <summary>The M18 AOT proof's mailable: a Markdown view with components, and an attachment.</summary>
    public sealed class ShippedMail(Shipment shipment) : Mailable
    {
        public override Envelope? Envelope() => new() { Subject = $"Order #{shipment.OrderId} shipped" };

        public override Content? Content() => new() { Markdown = new Views_Mail_Shipped(shipment) };

        public override IEnumerable<Attachment> Attachments() => [Attachment.FromData("invoice"u8.ToArray(), "invoice.txt").WithMime("text/plain")];
    }

    /// <summary>The same mail as a queueable mailable: its properties are the generated payload; it renders in the worker.</summary>
    public sealed class QueuedShippedMail : Mailable, IShouldQueue
    {
        public int OrderId { get; set; }
        public string Customer { get; set; } = "";
        public string Url { get; set; } = "";
        public List<string> Items { get; set; } = [];

        public override Envelope? Envelope() => new() { Subject = $"Order #{OrderId} shipped" };

        public override Content? Content() => new() { Markdown = new Views_Mail_Shipped(new Shipment(OrderId, Customer, Url, Items)) };
    }

    /// <summary>
    /// M18: render the mailable (HTML), send it through the array mailer (render, text part, MIME), and queue it on
    /// the request path, which only stores the payload: the database connection (one INSERT into PostgreSQL) and the
    /// redis connection (one push). No worker runs.
    /// </summary>
    [MemoryDiagnoser]
    public class MailBenchmarks
    {
        private static readonly Shipment Order = new(1042, "Ana & Bob", "https://shop.example.com/orders/1042", ["Book <one>", "Pen", "Notebook"]);
        private ServiceProvider _provider = null!;
        private IMailManager _mail = null!;
        private ArrayTransport _array = null!;

        [GlobalSetup]
        public void Setup()
        {
            var pg = Environment.GetEnvironmentVariable("BENCH_PG") ?? "Host=127.0.0.1;Port=5432;Database=laranet_bench_backlog";
            var services = new ServiceCollection();
            services.AddLogging();
            var dataSource = NpgsqlDataSource.Create(pg);
            services.AddSingleton(dataSource);
            services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("BENCH_REDIS") ?? "127.0.0.1:6379,defaultDatabase=11"));
            services.AddQueue(queue =>
            {
                queue.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>(), o => o.Table = "bench_mail_jobs");
                queue.AddRedis("redis", static sp => sp.GetRequiredService<IConnectionMultiplexer>(), o => { o.Database = 11; o.Prefix = "bench-backlog:mail:"; });
                queue.UseInMemoryFailedJobs();
                queue.UseInMemoryBatches();
            });
            services.AddMail(options =>
            {
                options.AppName = "LaraNet Bench";
                options.AppUrl = "http://localhost:8080";
                options.Default = "array";
                options.AddArray("array");
                options.From = new Address("hello@example.com", "LaraNet Bench");
            });
            _provider = services.BuildServiceProvider();
            new DatabaseQueue(_provider, dataSource, new DatabaseQueueOptions { Table = "bench_mail_jobs" }).EnsureTableAsync().GetAwaiter().GetResult();
            _mail = _provider.GetRequiredService<IMailManager>();
            _array = (ArrayTransport)_mail.Mailer("array").Transport;
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            using (var drop = _provider.GetRequiredService<NpgsqlDataSource>().CreateCommand("DROP TABLE IF EXISTS bench_mail_jobs"))
                drop.ExecuteNonQuery();
            var mux = _provider.GetRequiredService<IConnectionMultiplexer>();
            foreach (var key in mux.GetServer(mux.GetEndPoints()[0]).Keys(11, "bench-backlog:mail:*"))
                mux.GetDatabase(11).KeyDelete(key);
            _provider.Dispose();
        }

        private static QueuedShippedMail Queued() => new() { OrderId = Order.OrderId, Customer = Order.Customer, Url = Order.Url, Items = [.. Order.Items] };

        [Benchmark(Baseline = true)] public string RenderHtml() => new ShippedMail(Order).Render(_provider);

        [Benchmark]
        public async Task SendToArrayMailer()
        {
            await _mail.To(new Address("ana@example.com", "Ana & Bob")).SendAsync(new ShippedMail(Order));
            _array.Flush();
        }

        [Benchmark] public Task QueueOnDatabase() => _mail.To("ana@example.com").QueueAsync(Queued().OnConnection("database"));

        [Benchmark] public Task QueueOnRedis() => _mail.To("ana@example.com").QueueAsync(Queued().OnConnection("redis"));
    }
}
