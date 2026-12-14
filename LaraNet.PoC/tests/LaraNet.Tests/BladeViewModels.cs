using System.Text.Json.Serialization;

namespace LaraNet.Tests.ViewModels;

public sealed record Post(string Title, string Author, bool IsDraft);

public sealed record PostListPage(string Author, IReadOnlyList<Post> Posts, IEnumerable<string> Tags);

public sealed record EscapingItem(string Name);

public sealed class EscapingPage
{
    public string Text { get; init; } = string.Empty;
    public string TrustedHtml { get; init; } = string.Empty;
    public int Number { get; init; }
    public decimal Price { get; init; }
    public bool Flag { get; init; }
    public string? Missing { get; init; }
    public EscapingItem Item { get; init; } = new("x");
}

[JsonSerializable(typeof(EscapingItem))]
public sealed partial class EscapingJsonContext : JsonSerializerContext;

public sealed class HelpersPage
{
    public bool Checked { get; init; }
    public bool Enabled { get; init; }
    public bool Locked { get; init; }
    public string Selected { get; init; } = "a";
    public string? Note { get; init; }
    public string? Missing { get; init; }
    public int[][] Grid { get; init; } = [];
    public int Remaining { get; private set; } = 2;

    public bool Countdown() => Remaining-- > 0;
}

public sealed class ThrowingPage
{
    public string Explode() => throw new InvalidOperationException("boom from the model");
}
