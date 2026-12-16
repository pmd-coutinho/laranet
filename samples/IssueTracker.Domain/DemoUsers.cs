namespace IssueTracker.Domain;

public sealed record User(int Id, string Name);

/// <summary>
/// Two fixed demo users with static bearer tokens. This stands in for a real identity provider.
/// <c>Authorization: Bearer alice-token</c> authenticates Alice (id 1), <c>bob-token</c> Bob (id 2).
/// </summary>
public static class DemoUsers
{
    public static readonly User Alice = new(1, "alice");
    public static readonly User Bob = new(2, "bob");

    public const string AliceToken = "alice-token";
    public const string BobToken = "bob-token";

    /// <summary>Returns the user for an <c>Authorization</c> header value, or null when missing or unknown.</summary>
    public static User? FromAuthorizationHeader(string? header)
    {
        const string scheme = "Bearer ";
        if (header is null || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        var token = header.AsSpan(scheme.Length).Trim();
        if (token.SequenceEqual(AliceToken)) return Alice;
        if (token.SequenceEqual(BobToken)) return Bob;
        return null;
    }
}
