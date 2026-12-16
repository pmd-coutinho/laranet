using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using Publishing.Data;

namespace Publishing.App.App.Services;

/// <summary>
/// M17: the sample's user provider (Laravel's <c>config/auth.php</c> <c>providers.users</c>) over the seeded authors.
/// Sample only: every author's password is <see cref="DemoPassword"/>, like Laravel's factories, stored as
/// <see cref="DemoPasswordHash"/>, a bcrypt hash Laravel's <c>Hash::make('password')</c> produced (cost 12). The
/// session guard checks it with <c>Hash::check</c>, so sign-in goes through the same code as an application's
/// EF Core users. Emails match case-insensitively after trimming, as the sample's sign-in always did.
/// </summary>
public sealed class SessionAuthors(IHasher hasher) : UserProvider<AuthenticatedAuthor>(hasher)
{
    public const string DemoPassword = "password";

    /// <summary>Laravel 12 <c>Hash::make('password')</c> (PHP 8.4, cost 12), from a conformance/m17-laravel run.</summary>
    public const string DemoPasswordHash = "$2y$12$ueqMTtTbmQ3EjF7Yr/ddmeTPLE2MYOZuFV6cwgBcARAWqsQ7fSIp2";

    private static readonly AuthenticatedAuthor[] Authors = PostDatabaseInitializer.CanonicalSeedAuthors
        .Select(static a => new AuthenticatedAuthor(a.Id, a.Name, a.Email))
        .ToArray();

    public static AuthenticatedAuthor? Find(string userId)
    {
        if (!int.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        foreach (var author in Authors)
        {
            if (author.Id == id)
                return author;
        }
        return null;
    }

    public override ValueTask<AuthenticatedAuthor?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        => new(Find(identifier));

    public override ValueTask<AuthenticatedAuthor?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        AuthenticatedAuthor? match = null;
        if (credentials.TryGetValue("email", out var email) && email is not null)
        {
            foreach (var author in Authors)
            {
                if (string.Equals(author.Email, email.Trim(), StringComparison.OrdinalIgnoreCase))
                    match = author;
            }
        }
        return new(match);
    }

    // The seeded authors are fixed: nothing to save (no remember tokens; the hash never needs a rehash at cost 12).
    protected override ValueTask SaveAsync(AuthenticatedAuthor user, CancellationToken ct) => ValueTask.CompletedTask;

    public override string GetAuthIdentifier(AuthenticatedAuthor user) => user.IdText;

    public override string? GetAuthPassword(AuthenticatedAuthor user) => DemoPasswordHash;

    public override void SetAuthPassword(AuthenticatedAuthor user, string hash)
    {
    }

    public override string? GetRememberToken(AuthenticatedAuthor user) => null;

    public override void SetRememberToken(AuthenticatedAuthor user, string? token)
    {
    }
}
