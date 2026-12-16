extern alias Sample;

using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using Author = Sample::Publishing.App.App.Notifications.Author;
using DeliverPublicationNotification = Sample::Publishing.App.App.Jobs.DeliverPublicationNotification;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18: the publishing app's real notification. Publishing a post queues M16's delivery job; the worker notifies the
/// author by mail (received by Mailpit) and in the database (the <c>notifications</c> table, id = the outbox event
/// id, so a retried delivery stores one row).
/// </summary>
[Collection("PostgresM1")]
public sealed class PublishingNotificationM18Tests : IAsyncLifetime, IDisposable
{
    private PostTestSchema _schema = null!;
    private readonly Mailpit _mailpit = new();

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    public void Dispose() => _mailpit.Dispose();

    private Application BuildApp(string from) => Application.Configure()
        .WithProviders(p => p.Add(new AppServiceProvider(_schema.ConnectionString, maxPoolSize: 16)))
        .WithServices(s =>
        {
            s.AddSingleton<ILogger<HttpKernel>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<HttpKernel>.Instance);
            s.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions { BaseRetryDelay = TimeSpan.Zero }));
            var mail = new MailOptions { AppName = "LaraNet", AppUrl = "http://localhost:8080", Default = "smtp", From = new Address(from, "LaraNet") };
            mail.AddSmtp("smtp", smtp =>
            {
                smtp.Host = Mailpit.Host;
                smtp.Port = Mailpit.SmtpPort;
                smtp.AutoTls = false;
            });
            s.Replace(ServiceDescriptor.Singleton(mail));
        })
        .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, false)))
        .Build();

    private static Task<int> WorkAsync(Application app) => new QueueWorker(app.Services) { ExitOverride = _ => { } }
        .DaemonAsync("database", DeliverPublicationNotification.Queue, new WorkerOptions
        {
            StopWhenEmpty = true,
            Sleep = 0,
            MaxTries = NotificationDefaults.MaxAttempts,
            HandleSignals = false,
            Memory = 0,
        });

    private static async Task<Guid> PublishAsync(Application app, string slug)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        await app.Kernel.HandleAsync(Request.Create("POST", $"/api/v1/posts/{slug}/publish"), CancellationToken.None, context.Response);
        Assert.Equal(200, context.Response.StatusCode);
        return JsonSerializer.Deserialize(body.ToArray(), PublishingJsonContext.Default.PublishPostResponse)!.Notification!.EventId;
    }

    [Fact]
    public async Task Publishing_a_post_notifies_its_author_by_mail_and_in_the_database()
    {
        var from = Mailpit.Marker() + "@laranet.dev";
        await using var app = BuildApp(from);
        var eventId = await PublishAsync(app, "draft-welcome");
        await WorkAsync(app);

        var summary = Assert.Single(await _mailpit.WaitForAsync(from, field: "from"));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        Assert.Equal("Your post was published", message.GetProperty("Subject").GetString());
        var to = Assert.Single(message.GetProperty("To").EnumerateArray());
        Assert.Equal("ada@laranet.dev", to.GetProperty("Address").GetString());
        // As in Laravel, the default mail route is the bare address (routeNotificationForMail returns the email).
        Assert.Equal("", to.GetProperty("Name").GetString());
        var text = message.GetProperty("Text").GetString()!.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("# Hello Ada Lovelace!", text);
        Assert.Contains("\"Draft Welcome\" is now live.", text);
        Assert.Contains("View post: http://localhost:8080/api/v1/published-posts/draft-welcome", text);

        var author = new Author(1, "Ada Lovelace", "ada@laranet.dev");
        var row = Assert.Single(await app.Services.GetRequiredService<DatabaseNotifications>().UnreadAsync(author));
        Assert.Equal(eventId.ToString(), row.Id);
        Assert.Equal(@"Publishing\App\App\Notifications\PostPublished", row.Type);
        Assert.Equal("Publishing.Data.AuthorEntity", row.NotifiableType);
        Assert.Equal("draft-welcome", (string)row.Data["slug"]!);

        // The diagnostics receiver still records the delivery.
        Assert.True(app.Services.GetRequiredService<DeduplicatingNotificationReceiver>().HasEffect(eventId));

        // A retried delivery of the same event stores no second row.
        var receiver = app.Services.GetRequiredService<INotificationReceiver>();
        await receiver.DeliverAsync(new PublicationNotificationMessage(eventId, row.Data["post_id"]!.GetValue<int>(), "draft-welcome", "Draft Welcome", "post.published", DateTimeOffset.UtcNow, 2));
        Assert.Single(await app.Services.GetRequiredService<DatabaseNotifications>().ForAsync(author));

        // The author's inbox over the app's API: listed, then marked as read; another author cannot mark it.
        var inbox = await GetJsonAsync(app, "/api/v1/me/notifications", author: 1);
        var item = Assert.Single(inbox.EnumerateArray());
        Assert.Equal(eventId.ToString(), item.GetProperty("id").GetString());
        Assert.Equal(@"Publishing\App\App\Notifications\PostPublished", item.GetProperty("type").GetString());
        Assert.Equal("1", item.GetProperty("notifiable_id").GetString());
        Assert.Equal("Draft Welcome", item.GetProperty("data").GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("read_at").ValueKind);
        Assert.Equal(404, (await SendAsync(app, "POST", $"/api/v1/me/notifications/{eventId}/read", author: 2)).StatusCode);
        Assert.Equal(204, (await SendAsync(app, "POST", $"/api/v1/me/notifications/{eventId}/read", author: 1)).StatusCode);
        Assert.Empty((await GetJsonAsync(app, "/api/v1/me/notifications?unread=1", author: 1)).EnumerateArray());
        Assert.Equal(JsonValueKind.String, Assert.Single((await GetJsonAsync(app, "/api/v1/me/notifications", author: 1)).EnumerateArray()).GetProperty("read_at").ValueKind);
        Assert.Equal(401, (await SendAsync(app, "GET", "/api/v1/me/notifications", author: null)).StatusCode);
    }

    private static async Task<(int StatusCode, byte[] Body)> SendAsync(Application app, string method, string pathAndQuery, int? author)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var split = pathAndQuery.Split('?', 2);
        var query = split.Length == 2 ? split[1].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length == 2 ? p[1] : "") : null;
        var headers = author is { } id ? new Dictionary<string, string> { ["Authorization"] = $"Bearer {AuthorTokens.ForAuthor(id)}" } : null;
        await app.Kernel.HandleAsync(Request.Create(method, split[0], null, headers, query), CancellationToken.None, context.Response);
        return (context.Response.StatusCode, body.ToArray());
    }

    private static async Task<JsonElement> GetJsonAsync(Application app, string pathAndQuery, int author)
    {
        var (status, body) = await SendAsync(app, "GET", pathAndQuery, author);
        Assert.Equal(200, status);
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
