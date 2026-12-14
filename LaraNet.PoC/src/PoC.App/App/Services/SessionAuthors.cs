using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Web;
using PoC.Data;

namespace PoC.App.App.Services;

/// <summary>
/// The sample's sign-in directory: the seeded authors. Sample only: every author's password is
/// <see cref="DemoPassword"/>, like Laravel's factories. A real application stores password hashes.
/// </summary>
public sealed class SessionAuthors : ISessionUserProvider
{
    public const string DemoPassword = "password";
    private static readonly byte[] DemoPasswordBytes = Encoding.UTF8.GetBytes(DemoPassword);

    private static readonly AuthenticatedAuthor[] Authors = PostDatabaseInitializer.CanonicalSeedAuthors
        .Select(static a => new AuthenticatedAuthor(a.Id, a.Name, a.Email))
        .ToArray();

    public ValueTask<object?> FindAsync(string userId, IServiceProvider services, CancellationToken ct)
        => new(Find(userId));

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

    /// <summary>The author with this email and password, or null. Compares the password in constant time.</summary>
    public static AuthenticatedAuthor? Attempt(string email, string password)
    {
        AuthenticatedAuthor? match = null;
        foreach (var author in Authors)
        {
            if (string.Equals(author.Email, email.Trim(), StringComparison.OrdinalIgnoreCase))
                match = author;
        }
        var passwordOk = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), DemoPasswordBytes);
        return passwordOk ? match : null;
    }
}
