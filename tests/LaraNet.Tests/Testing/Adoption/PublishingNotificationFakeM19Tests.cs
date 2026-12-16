extern alias Sample;

using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using Author = Sample::Publishing.App.App.Notifications.Author;
using DeliverPublicationNotification = Sample::Publishing.App.App.Jobs.DeliverPublicationNotification;
using PostPublished = Sample::Publishing.App.App.Notifications.PostPublished;

namespace LaraNet.Tests.Testing.Adoption;

// Inside the namespace: LaraNet.Tests.Mail (and LaraNet.Mail) would otherwise win over a top-level alias.
using Mail = LaraNet.Testing.Fakes.Mail;
using Notification = LaraNet.Testing.Fakes.Notification;

/// <summary>
/// M19 phase 2b adoption: M18's published-post notification tested the Laravel way, with <c>Notification::fake()</c>
/// and <c>Mail::fake()</c> instead of Mailpit (compare <c>PublishingNotificationM18Tests</c>, which checks the real
/// mail). Publishing a post over HTTP queues M16's delivery job; the worker runs the app's notifier, and the fakes
/// record what it sent.
/// </summary>
[Collection("PostgresM1")]
public sealed class PublishingNotificationFakeM19Tests : IAsyncLifetime
{
    private static readonly Author Ada = new(1, "Ada Lovelace", "ada@laranet.dev");

    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private TestApplication App()
    {
        var app = TestApplication.For(Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(_schema.ConnectionString, maxPoolSize: 16)))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<HttpKernel>.Instance);
                s.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions { BaseRetryDelay = TimeSpan.Zero }));
            })
            .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, false)))
            .Build());
        // Mail that escaped a fake would land here.
        app.Services.GetRequiredService<IMailManager>().DefaultDriver = "array";
        return app;
    }

    private static Task<int> WorkAsync(TestApplication app) => new QueueWorker(app.Services) { ExitOverride = _ => { } }
        .DaemonAsync("database", DeliverPublicationNotification.Queue, new WorkerOptions
        {
            StopWhenEmpty = true,
            Sleep = 0,
            MaxTries = NotificationDefaults.MaxAttempts,
            HandleSignals = false,
            Memory = 0,
        });

    private static async Task<string> PublishAsync(TestApplication app, string slug)
    {
        var response = await app.PostAsync($"/api/v1/posts/{slug}/publish");
        response.AssertOk();
        return (string)response.Json("notification.eventId")!;
    }

    private static ArrayTransport Array(TestApplication app) => (ArrayTransport)app.Services.GetRequiredService<IMailManager>().Mailer("array").Transport;

    [Fact]
    public async Task Publishing_a_post_notifies_its_author_on_mail_and_database()
    {
        await using var app = App();
        var notifications = Notification.Fake(app);

        var eventId = await PublishAsync(app, "draft-welcome");
        // Nothing is sent before the delivery job runs.
        notifications.AssertNothingSent();
        await WorkAsync(app);

        notifications.AssertSentTo<PostPublished>(Ada, (notification, channels) =>
            notification.Id == eventId
            && notification.Slug == "draft-welcome"
            && notification.Url.EndsWith("/api/v1/published-posts/draft-welcome", StringComparison.Ordinal)
            && channels.SequenceEqual([NotificationChannels.Mail, NotificationChannels.Database]));
        notifications.AssertSentToTimes<PostPublished>(Ada, 1);
        notifications.AssertNothingSentTo(new Author(2, "Grace Hopper", "grace@laranet.dev"));
        notifications.AssertCount(1);

        // The notification was recorded, not sent: no mail, no row.
        Assert.Empty(Array(app).Messages);
        Assert.Empty(await app.Services.GetRequiredService<DatabaseNotifications>().ForAsync(Ada));
    }

    [Fact]
    public async Task Under_the_mail_fake_the_row_is_stored_and_the_mail_is_not_sent()
    {
        await using var app = App();
        var mail = Mail.Fake(app);

        var eventId = await PublishAsync(app, "draft-welcome");
        await WorkAsync(app);

        // As in Laravel, a notification's mail is not a mailable, so Mail::fake() drops it and records nothing.
        mail.AssertNothingOutgoing();
        Assert.Empty(Array(app).Messages);
        var row = Assert.Single(await app.Services.GetRequiredService<DatabaseNotifications>().ForAsync(Ada));
        Assert.Equal(eventId, row.Id);
    }
}
