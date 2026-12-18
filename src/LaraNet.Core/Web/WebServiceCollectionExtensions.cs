using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Web;

/// <summary>Registers the web group and its services.</summary>
public static class WebServiceCollectionExtensions
{
    /// <summary>
    /// Registers what <c>router.Web()</c> routes need: the four web middleware, the cookie protector, URL generation,
    /// HTML error pages and a session store (the encrypted-cookie store unless one is registered). Encryption keys
    /// come from an <see cref="IDataProtectionProvider"/> you register, from <see cref="WebOptions.KeysDirectory"/>, or
    /// are generated in memory for this process.
    /// </summary>
    public static IServiceCollection AddWeb(this IServiceCollection services, Action<WebOptions>? configure = null)
    {
        var options = new WebOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDataProtectionProvider>(static sp =>
        {
            var web = sp.GetRequiredService<WebOptions>();
            return web.KeysDirectory is { Length: > 0 } directory
                ? DataProtectionProvider.Create(new DirectoryInfo(directory), static b => b.SetApplicationName("LaraNet"))
                : new EphemeralDataProtectionProvider();
        });
        services.TryAddSingleton<CookieProtector>();
        services.TryAddSingleton<ISessionStore, CookieSessionStore>();
        services.TryAddSingleton<IHtmlErrorPages, DefaultHtmlErrorPages>();
        services.TryAddSingleton(static sp => new UrlGenerator(sp.GetRequiredService<IRouter>()));
        services.TryAddSingleton<RenderWebErrors>();
        services.TryAddSingleton<StartSession>();
        services.TryAddSingleton<VerifyCsrfToken>();
        services.TryAddSingleton(static sp => new AuthenticateSession(sp.GetService<LaraNet.Core.Auth.AuthOptions>(), sp.GetService<ISessionUserProvider>()));
        return services;
    }

    /// <summary>Uses <typeparamref name="TStore"/> for sessions, replacing the cookie store.</summary>
    public static IServiceCollection AddSessionStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>(this IServiceCollection services)
        where TStore : class, ISessionStore
    {
        services.Replace(ServiceDescriptor.Singleton<ISessionStore, TStore>());
        return services;
    }

    /// <summary>Uses <paramref name="factory"/>'s store for sessions, replacing the cookie store.</summary>
    public static IServiceCollection AddSessionStore(this IServiceCollection services, Func<IServiceProvider, ISessionStore> factory)
    {
        services.Replace(ServiceDescriptor.Singleton(factory));
        return services;
    }

    /// <summary>
    /// M25: Laravel's <c>file</c> session driver: <see cref="FileSessionStore"/> in <paramref name="directory"/>
    /// (default <c>storage/framework/sessions</c>), with the web options' idle timeout as the lifetime.
    /// </summary>
    public static IServiceCollection AddFileSessions(this IServiceCollection services, string? directory = null)
        => services.AddSessionStore(sp => new FileSessionStore(
            directory ?? Path.Combine((sp.GetService<Configuration.ApplicationPaths>() ?? new Configuration.ApplicationPaths()).StoragePath, "framework", "sessions"),
            sp.GetRequiredService<WebOptions>().IdleTimeout,
            sp.GetService<TimeProvider>()));

    /// <summary>Restores signed-in users from the session with <typeparamref name="TProvider"/> (a singleton).</summary>
    public static IServiceCollection AddSessionUsers<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>(this IServiceCollection services)
        where TProvider : class, ISessionUserProvider
    {
        services.Replace(ServiceDescriptor.Singleton<ISessionUserProvider, TProvider>());
        return services;
    }

    /// <summary>Serves files from <paramref name="root"/> for requests no route matches.</summary>
    public static IServiceCollection AddStaticFiles(this IServiceCollection services, string root, Action<StaticFileOptions>? configure = null)
    {
        var options = new StaticFileOptions { Root = root };
        configure?.Invoke(options);
        services.AddSingleton<IUnmatchedRequestHandler>(sp => new StaticFileHandler(options, sp.GetServices<StaticFileMount>()));
        return services;
    }

    /// <summary>
    /// Registers <see cref="Vite"/> and, for development, the dev-server proxy. A later call replaces the
    /// <see cref="Vite"/> settings (M11: an app's provider registers Vite for its root view; a test or host can still
    /// point it elsewhere).
    /// </summary>
    public static IServiceCollection AddVite(this IServiceCollection services, ViteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        services.Replace(ServiceDescriptor.Singleton(new Vite(options)));
        // One proxy however often AddVite is called. It reads its host rules from the registered Vite, so the last
        // call's settings apply to both the tags and the proxy.
        if (!services.Any(static d => d.ServiceType == typeof(ViteDevProxyRegistration)))
        {
            services.AddSingleton<ViteDevProxyRegistration>();
            // M25: neither proxy exists in production, even when a stray public/hot file names a dev server.
            services.AddSingleton<IUnmatchedRequestHandler>(static sp => IsProduction(sp)
                ? NoUnmatchedHandler.Instance
                : new ViteDevProxy(sp.GetRequiredService<Vite>(), new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
            // The HMR proxy holds long-lived sockets to the dev server, so it is narrower still: only an environment
            // named local or development has it.
            services.AddSingleton(static sp => IsDevelopment(sp) ? new ViteHmrProxy(sp.GetRequiredService<Vite>()) : null!);
        }
        return services;
    }

    private sealed class ViteDevProxyRegistration;

    private static bool IsDevelopment(IServiceProvider services)
        => services.GetService<Configuration.ApplicationEnvironment>() is { } environment && environment.Is("local", "development");

    private static bool IsProduction(IServiceProvider services)
        => services.GetService<Configuration.ApplicationEnvironment>() is { } environment && environment.IsProduction();

    private sealed class NoUnmatchedHandler : IUnmatchedRequestHandler
    {
        public static readonly NoUnmatchedHandler Instance = new();

        public ValueTask<Http.Response?> TryHandleAsync(Http.Request request) => new((Http.Response?)null);
    }
}
