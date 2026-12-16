extern alias Sample;

using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Npgsql;
using Publishing.Data;
using LaraNet.Core.Cache;
using LaraNet.Core.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using SampleWebRoutes = Sample::Publishing.App.Routes.WebRoutes;

namespace LaraNet.Tests.Cache;

/// <summary>
/// M13 browser contract: the publishing app caches the published-post list and forgets it on publish and edit. The
/// test renames a published post behind the app's back (plain SQL): while the list is cached the page keeps the old
/// title; after an edit, a publish through the page, or a publish through the API, the page shows the database again.
/// </summary>
public sealed class BrowserContractM13Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    [Theory]
    [InlineData("array", false)]
    [InlineData("database", false)]
    [InlineData("array", true)] // the API publish goes through HelperPublishingController
    public async Task PostList_IsCached_AndPublishAndEditInvalidateIt(string cacheStore, bool useDataHelpers)
    {
        var port = TestPorts.Free();
        // The sample app as BrowserM9Tests builds it, with the cache store LARANET_CACHE_STORE would pick.
        await using var app = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(_schema.ConnectionString, cacheStore: cacheStore)))
            .WithRoutes(r => r.Map(router =>
            {
                ApiRoutes.Define(router, useDataHelpers);
                SampleWebRoutes.Define(router, withDatabase: true);
            }))
            .Build();
        Assert.Equal(cacheStore, app.Services.GetRequiredService<CacheRepository>().Name);
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var ada = new PageBrowser(client);

        var login = await ada.OpenAsync("/login");
        await ada.SubmitAsync(login.QuerySelector<IHtmlFormElement>("main form")!, ("email", "ada@laranet.dev"), ("password", "password"));
        Assert.Equal("/posts", ada.Path);
        Assert.Equal("Seeded Post 100 by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts")));

        // Renamed behind the app's back: the cached list still shows the old title.
        await RenameAsync("Seeded Post 100", "Renamed once");
        Assert.Equal("Seeded Post 100 by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts")));
        Assert.Equal("Seeded Post 100 by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts?size=5")));

        // Create a draft, then edit it: the edit forgets the cached list.
        var create = await ada.OpenAsync("/posts/create");
        var edit = await ada.SubmitAsync(create.QuerySelector<IHtmlFormElement>("main form")!, ("slug", "m13-cached"), ("title", "Cached draft"), ("body", "First"));
        Assert.Equal("/posts/m13-cached/edit", ada.Path);
        Assert.Equal("Seeded Post 100 by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts"))); // creating a draft changes nothing published
        edit = await ada.OpenAsync("/posts/m13-cached/edit");
        await ada.SubmitAsync(edit.QuerySelector<IHtmlFormElement>("form[action='/posts/m13-cached']")!, ("title", "Edited draft"));
        Assert.Equal("Renamed once by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts")));

        // Publish through the page: the new post heads the list, and the next rename shows too.
        await RenameAsync("Renamed once", "Renamed twice");
        Assert.Equal("Renamed once by Ada Lovelace", FirstPublished(await ada.OpenAsync("/posts")));
        edit = await ada.OpenAsync("/posts/m13-cached/edit");
        var published = await ada.SubmitAsync(edit.QuerySelector<IHtmlFormElement>("form[action='/posts/m13-cached/publish']")!);
        Assert.Equal("/posts", ada.Path);
        var titles = published.QuerySelectorAll("ul.published li").Select(static li => li.TextContent).ToArray();
        Assert.Equal("Edited draft by Ada Lovelace", titles[0]);
        Assert.Equal("Renamed twice by Ada Lovelace", titles[1]);

        // Publish through the JSON API (another controller, no session): the page sees it at once.
        await RenameAsync("Renamed twice", "Renamed thrice");
        Assert.Equal("Renamed twice by Ada Lovelace", (await ada.OpenAsync("/posts")).QuerySelectorAll("ul.published li")[1].TextContent);
        var draft = await AnyDraftSlugAsync();
        using (var api = await client.PostAsync($"/api/v1/posts/{draft}/publish", content: null))
            Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        var afterApi = await ada.OpenAsync("/posts?size=100");
        Assert.Contains("Renamed thrice by Ada Lovelace", afterApi.QuerySelectorAll("ul.published li").Select(static li => li.TextContent));
    }

    private static string FirstPublished(IDocument page) => page.QuerySelector("ul.published li")!.TextContent;

    private async Task RenameAsync(string from, string to)
    {
        await using var connection = new NpgsqlConnection(_schema.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE posts SET title = @to WHERE title = @from", connection);
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("to", to);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<string> AnyDraftSlugAsync()
    {
        await using var connection = new NpgsqlConnection(_schema.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT slug FROM posts WHERE status = @draft ORDER BY id LIMIT 1", connection);
        command.Parameters.AddWithValue("draft", PostStatus.Draft);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>A small browser: parses each page, follows redirects with GET, submits forms from their DOM.</summary>
    private sealed class PageBrowser(HttpClient client)
    {
        private static readonly HtmlParser Parser = new();
        private readonly Browser _browser = new(client);

        public string Path { get; private set; } = "/";
        public IDocument Page { get; private set; } = Parser.ParseDocument(string.Empty);

        public Task<IDocument> OpenAsync(string path) => SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        public Task<IDocument> SubmitAsync(IHtmlFormElement form, params (string Name, string Value)[] values)
        {
            var fields = new List<KeyValuePair<string, string>>();
            foreach (var element in form.QuerySelectorAll("input[name], textarea[name]"))
            {
                var value = element switch
                {
                    IHtmlInputElement input => input.Value,
                    IHtmlTextAreaElement area => area.Value,
                    _ => string.Empty,
                };
                fields.Add(new(element.GetAttribute("name")!, value));
            }
            foreach (var (name, value) in values)
            {
                var index = fields.FindIndex(f => f.Key == name);
                Assert.True(index >= 0, $"The form posting to {form.GetAttribute("action")} has no field '{name}'");
                fields[index] = new(name, value);
            }
            return SendAsync(new HttpRequestMessage(HttpMethod.Post, form.GetAttribute("action")) { Content = new FormUrlEncodedContent(fields) });
        }

        private async Task<IDocument> SendAsync(HttpRequestMessage message)
        {
            message.Headers.Referrer = new Uri(client.BaseAddress!, Path);
            var response = await _browser.SendAsync(message);
            for (var i = 0; i < 5 && (int)response.StatusCode is >= 300 and < 400; i++)
            {
                var location = response.Headers.Location!.OriginalString;
                response.Dispose();
                response = await _browser.SendAsync(new HttpRequestMessage(HttpMethod.Get, location));
            }
            Path = response.RequestMessage!.RequestUri!.AbsolutePath;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            response.Dispose();
            Page = Parser.ParseDocument(_browser.LastBody ?? string.Empty);
            return Page;
        }
    }
}
