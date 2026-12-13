using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

public sealed class HostingTests
{
    [Fact]
    public void ReusesContextWithFreshFeaturesAfterFailure()
    {
        var host = new FrameworkHttpApplication(Application.Configure().Build().Kernel);
        var features = new ConnectionFeatures();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Path = "/first" });
        var first = host.CreateContext(features);
        Assert.Equal("/first", first.Request.Path.Value);
        first.Items["old"] = 1;
        host.DisposeContext(first, new IOException());

        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Path = "/second" });
        features.Set<IItemsFeature>(null);
        var second = host.CreateContext(features);
        Assert.Same(first, second);
        Assert.Equal("/second", second.Request.Path.Value);
        Assert.Empty(second.Items);
        host.DisposeContext(second, null);
    }

    private sealed class ConnectionFeatures : FeatureCollection, IHostContextContainer<DefaultHttpContext>
    {
        public DefaultHttpContext? HostContext { get; set; }
    }

    [Fact]
    public async Task ScopedServiceIsAliveDuringResponseWriteAndDisposedAfterwards()
    {
        Tracker? seen = null;
        var app = Application.Configure()
            .WithServices(s => s.AddScoped<Tracker>())
            .WithRoutes(routes => routes.Map(r => r.Get("/write", (services, request) =>
            {
                var tracker = services.GetRequiredService<Tracker>();
                return ValueTask.FromResult(Response.Custom(200, "text/plain", async (_, _) =>
                {
                    await Task.Yield();
                    seen = tracker;
                    Assert.False(tracker.Disposed);
                    Assert.Same(tracker, request.Services.GetRequiredService<Tracker>());
                }));
            })))
            .Build();

        var host = new FrameworkHttpApplication(app.Kernel);
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = "GET", Path = "/write" });
        features.Set<IHttpResponseFeature>(new HttpResponseFeature());
        var context = host.CreateContext(features);
        await host.ProcessRequestAsync(context);
        Assert.True(seen?.Disposed);
        Assert.Equal(200, context.Response.StatusCode);
        host.DisposeContext(context, null);
    }

    private sealed class Tracker : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
        }
    }
}
