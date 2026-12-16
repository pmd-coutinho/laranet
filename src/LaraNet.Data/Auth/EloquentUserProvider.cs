using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Auth;

/// <summary>
/// Laravel's <c>EloquentUserProvider</c> over an EF Core <see cref="DbContext"/>: users are <typeparamref name="TUser"/>
/// rows found with the queries <c>[Authenticatable]</c> generates (<c>where id = ?</c>, and one <c>where</c> per
/// credential except those whose key contains <c>password</c>). Rehashes and remember tokens are saved with
/// <c>SaveChangesAsync</c> on the request's context, as Laravel's <c>$user-&gt;save()</c> would.
/// </summary>
public class EloquentUserProvider<TContext, TUser>(TContext context, IHasher hasher) : UserProvider<TUser>(hasher)
    where TContext : DbContext
    where TUser : class, IAuthenticatableModel<TUser>
{
    protected TContext Context { get; } = context ?? throw new ArgumentNullException(nameof(context));

    public override async ValueTask<TUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return TUser.WhereIdentifier(identifier) is { } where
            ? await Context.Set<TUser>().FirstOrDefaultAsync(where, ct).ConfigureAwait(false)
            : null;
    }

    public override async ValueTask<TUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        // Laravel: no credentials, or only password ones, finds nobody.
        IQueryable<TUser> query = Context.Set<TUser>();
        var any = false;
        foreach (var (key, value) in LookupCredentials(credentials))
        {
            query = query.Where(TUser.WhereCredential(key, value));
            any = true;
        }
        return any ? await query.FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
    }

    protected override async ValueTask SaveAsync(TUser user, CancellationToken ct)
    {
        if (Context.Entry(user).State == EntityState.Detached)
            Context.Attach(user).State = EntityState.Modified;
        await Context.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

public static class EloquentUserProviderAuthOptionsExtensions
{
    /// <summary>
    /// Laravel's <c>'driver' =&gt; 'eloquent'</c> provider: <paramref name="name"/> serves <typeparamref name="TUser"/>
    /// from the request's <typeparamref name="TContext"/>.
    /// </summary>
    public static AuthOptions EloquentProvider<TContext, TUser>(this AuthOptions options, string name = "users")
        where TContext : DbContext
        where TUser : class, IAuthenticatableModel<TUser>
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Provider(name, static sp => new EloquentUserProvider<TContext, TUser>(
            sp.GetRequiredService<TContext>(), sp.GetRequiredService<IHasher>()));
    }
}
