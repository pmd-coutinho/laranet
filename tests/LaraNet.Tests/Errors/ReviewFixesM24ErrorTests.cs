using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Errors;

/// <summary>
/// M24 review fixes for errors: the debug page masks secret configuration values (ConfigRepository, AppConfig,
/// IConfiguration), every connection string, and every user-secrets value, wherever they came from; and the static
/// report helpers use the handler of the application whose request is running, not the one built last.
/// </summary>
public sealed class ReviewFixesM24ErrorTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("m24-debug-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ServiceCollection Debug()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?>
        {
            ["app"] = new ConfigTree { ["debug"] = true },
            ["services"] = new ConfigTree { ["stripe"] = new ConfigTree { ["secret"] = "sk_repository_only_5e1f" } },
        }));
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddExceptionHandling();
        return services;
    }

    private static async Task<string> RenderAsync(IServiceProvider services, string message, bool html)
    {
        var error = new InvalidOperationException(message);
        var request = html ? M24Http.HtmlRequest(services) : M24Http.JsonRequest(services);
        return await M24Http.BodyAsync(await ExceptionHandler.For(services).RenderAsync(request, error, html));
    }

    [Fact]
    public async Task A_secret_only_in_appsettings_development_is_masked()
    {
        var file = Path.Combine(_directory, "appsettings.Development.json");
        await File.WriteAllTextAsync(file, """
            {
              "Payments": { "ApiKey": "dev-only-api-key-77aa" },
              "ConnectionStrings": { "Default": "Host=db;Password=dev-only-db-pass-88bb" },
              "Logging": { "Level": "ordinary-value-4242" }
            }
            """);
        var services = Debug();
        services.AddSingleton(AppConfig.Load(file));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddJsonFile(file).Build());
        await using var provider = services.BuildServiceProvider();
        foreach (var html in new[] { false, true })
        {
            var body = await RenderAsync(provider, "failed: dev-only-api-key-77aa Host=db;Password=dev-only-db-pass-88bb sk_repository_only_5e1f ordinary-value-4242", html);
            Assert.DoesNotContain("dev-only-api-key-77aa", body, StringComparison.Ordinal);
            Assert.DoesNotContain("dev-only-db-pass-88bb", body, StringComparison.Ordinal);
            Assert.DoesNotContain("sk_repository_only_5e1f", body, StringComparison.Ordinal);
            // An ordinary value is not a secret.
            Assert.Contains("ordinary-value-4242", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_secret_only_in_user_secrets_is_masked()
    {
        var file = Path.Combine(_directory, "secrets.json");
        await File.WriteAllTextAsync(file, """{ "Mail:Relay": "user-secret-relay-99cc", "Nested": { "Value": "user-secret-nested-00dd" } }""");
        var services = Debug();
        services.AddSingleton(new UserSecretsFile(file));
        await using var provider = services.BuildServiceProvider();
        var body = await RenderAsync(provider, "user-secret-relay-99cc and user-secret-nested-00dd", html: false);
        Assert.DoesNotContain("user-secret-relay-99cc", body, StringComparison.Ordinal);
        Assert.DoesNotContain("user-secret-nested-00dd", body, StringComparison.Ordinal);
    }

    public sealed class Reporter
    {
        public Response Report()
        {
            ErrorHelpers.Report(new InvalidOperationException("reported"));
            return Response.Text("ok");
        }
    }

    [Fact]
    public async Task The_static_report_helper_uses_the_handler_of_the_running_application()
    {
        var reportedBy = new List<string>();
        ServiceProvider App(string name)
        {
            var services = new ServiceCollection();
            services.AddSingleton<Reporter>();
            services.AddExceptionHandling(e => e.Report<InvalidOperationException>(_ =>
            {
                lock (reportedBy)
                    reportedBy.Add(name);
            }).Stop());
            var provider = services.BuildServiceProvider();
            ExceptionHandlerStartup.Validate(provider);
            return provider;
        }

        await using var first = App("first");
        await using var second = App("second");
        var router = new RadixRouter();
        router.Get("/m24-review/report", (services, request) => ValueTask.FromResult(services.GetRequiredService<Reporter>().Report()));

        async Task SendAsync(IServiceProvider services)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/m24-review/report";
            context.Response.Body = new MemoryStream();
            await Task.Run(() => new HttpKernel(services, router).HandleAsync(new Request(context.Request), default, context.Response));
            Assert.Equal("ok", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        }

        // The second application was built last; a request of the first still reports through the first.
        await SendAsync(first);
        await SendAsync(second);
        await SendAsync(first);
        Assert.Equal(["first", "second", "first"], reportedBy);
    }
}
