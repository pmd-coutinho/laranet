using System.Collections.Concurrent;

namespace LaraNet.Core.Auth;

/// <summary>
/// The user providers registered with <see cref="AuthOptions.SingletonProvider"/>: each is built once, from the
/// application's root service provider (this is a singleton, so the container hands it the root), never from a
/// request's scope. A factory therefore cannot capture one request's scoped services in an instance every request
/// shares.
/// </summary>
internal sealed class SingletonUserProviders(AuthOptions options, IServiceProvider root)
{
    private readonly ConcurrentDictionary<string, IUserProvider> _built = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public IUserProvider Get(string name)
    {
        if (_built.TryGetValue(name, out var provider))
            return provider;
        lock (_gate)
        {
            if (_built.TryGetValue(name, out provider))
                return provider;
            var factory = options.SingletonProviderFactory(name)
                          ?? throw new InvalidOperationException($"Authentication user provider [{name}] is not a singleton provider.");
            provider = factory(root) ?? throw new InvalidOperationException($"The singleton provider factory for [{name}] returned null.");
            _built[name] = provider;
            return provider;
        }
    }
}
