using LaraNet.Core.Hashing;
using LaraNetVue.App.Models;

namespace LaraNetVue.Database.Factories;

/// <summary>Simple factory for creating <see cref="User"/> records in tests and seeders.</summary>
public static class UserFactory
{
    private static readonly IHasher DefaultHasher = new BcryptHasher(12);

    public static User Create(
        string? name = null,
        string? email = null,
        string password = "password",
        bool verified = true,
        IHasher? hasher = null)
    {
        var unique = Guid.NewGuid().ToString("N")[..8];
        return new User
        {
            Name = name ?? $"User {unique}",
            Email = (email ?? $"user-{unique}@example.com").ToLowerInvariant(),
            Password = (hasher ?? DefaultHasher).Make(password),
            EmailVerifiedAt = verified ? DateTimeOffset.UtcNow : null,
            RememberToken = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    public static User Unverified(string? name = null, string? email = null, string password = "password", IHasher? hasher = null)
        => Create(name, email, password, verified: false, hasher);
}
