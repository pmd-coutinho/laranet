extern alias Sample;

using LaraNet.Core.Hosting;
using LaraNet.Core.Routing;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using SampleWebRoutes = Sample::Publishing.App.Routes.WebRoutes;

namespace LaraNet.Tests.Testing;

/// <summary>M19: the sample application as builders, so <see cref="TestApplication.Create"/> can install its test clock.</summary>
internal static class M19Apps
{
    public static readonly AuthenticatedAuthor Ada = new(1, "Ada Lovelace", "ada@laranet.dev");
    public static readonly AuthenticatedAuthor Grace = new(2, "Grace Hopper", "grace@laranet.dev");

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";

    /// <summary>The same application as <c>BrowserM9Tests.BuildSampleApp</c>, before <c>Build()</c>.</summary>
    public static ApplicationBuilder Sample(
        Action<IServiceCollection>? services = null,
        Action<IRouter>? routes = null,
        string? connectionString = null,
        string? sessionStore = null)
        => Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(connectionString, sessionStore: sessionStore)))
            .WithServices(s => services?.Invoke(s))
            .WithRoutes(r => r.Map(router =>
            {
                if (connectionString is null)
                {
                    ApiRoutes.Define(router);
                    SampleWebRoutes.Define(router);
                }
                else
                {
                    ApiRoutes.Define(router, useDataHelpers: false);
                    SampleWebRoutes.Define(router, withDatabase: true);
                }
                routes?.Invoke(router);
            }));

    /// <summary>The in-memory sample app under test, with <c>ActingAs</c> reading the author's ID.</summary>
    public static TestApplication InMemory(Action<IServiceCollection>? services = null, Action<IRouter>? routes = null)
        => TestApplication.Create(Sample(services, routes), Options);

    public static void Options(TestApplicationOptions options)
        => options.UserId = static user => user is AuthenticatedAuthor author ? author.IdText : null;
}
