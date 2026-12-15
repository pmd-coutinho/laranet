using System.Net;
using System.Text.RegularExpressions;
using LaraNet.Testing;
using Xunit;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>
/// The original browser tests' form posts (<c>Browser.PostFormAsync</c>): the <c>_token</c> field comes from the last
/// page that rendered one, as a browser submits it, rather than from the test client's automatic <c>X-CSRF-TOKEN</c>.
/// That proves the page renders the session's current token: a page with a stale or missing token makes the post
/// answer 419. Laravel's own tests skip this (its <c>VerifyCsrfToken</c> passes while running unit tests); the adopted
/// tests keep it because their originals asserted it.
/// </summary>
internal sealed partial class RenderedTokenForms
{
    private readonly TestApplication _app;

    public RenderedTokenForms(TestApplication app)
    {
        _app = app.WithoutAutomaticCsrfToken();
    }

    /// <summary>The token of the last page that rendered a <c>_token</c> field.</summary>
    public string? Token { get; private set; }

    public async Task<TestResponse> GetAsync(string uri, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => Track(await _app.GetAsync(uri, headers));

    /// <summary>Posts a form with <c>_token</c> from the last page, which must have rendered one.</summary>
    public async Task<TestResponse> PostFormAsync(string uri, IEnumerable<KeyValuePair<string, string>>? fields = null, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => Track(await _app.PostAsync(uri, [.. fields ?? [], new("_token", RequireToken(uri))], headers));

    /// <summary>Posts a multipart form with <c>_token</c> from the last page.</summary>
    public async Task<TestResponse> PostMultipartAsync(string uri, IEnumerable<TestFile> files, IEnumerable<KeyValuePair<string, string>>? headers = null)
        => Track(await _app.PostMultipartAsync(uri, [new("_token", RequireToken(uri))], files, headers));

    /// <summary>Follows a redirect with a GET, as the original's FollowAsync did; any other response is returned as it is.</summary>
    public async Task<TestResponse> FollowAsync(TestResponse response)
    {
        for (var i = 0; i < 5 && response.StatusCode is >= 300 and < 400; i++)
            response = await GetAsync(response.Location!);
        return response;
    }

    private string RequireToken(string uri)
    {
        Assert.True(Token is not null, $"POST {uri}: no page rendered a _token field to post.");
        return Token!;
    }

    /// <summary>The original LoginAsync: the login page, then its form.</summary>
    public async Task<TestResponse> LoginAsync(string email = "ada@laranet.dev", string password = "password")
    {
        (await GetAsync("/login")).AssertOk();
        return await PostFormAsync("/login", [new("email", email), new("password", password)]);
    }

    private TestResponse Track(TestResponse response)
    {
        if (TokenPattern().Match(response.Content) is { Success: true } match)
            Token = WebUtility.HtmlDecode(match.Groups[1].Value);
        return response;
    }

    [GeneratedRegex("name=\"_token\" value=\"([^\"]*)\"")]
    private static partial Regex TokenPattern();
}
