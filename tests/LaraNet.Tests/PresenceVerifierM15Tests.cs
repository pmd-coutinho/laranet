using System.Text.Json;
using LaraNet.Core.Validation;
using LaraNet.Data.Validation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M15: <c>unique</c> and <c>exists</c> on PostgreSQL through <see cref="EfPresenceVerifier"/>, in a schema of their own
/// (seeded with the publishing app's posts and authors, dropped afterwards).
/// </summary>
[Collection("PostgresM1")]
public sealed class PresenceVerifierM15Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private PublishingDbContext _db = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
        _db = new PublishingDbContext(new DbContextOptionsBuilder<PublishingDbContext>().UseNpgsql(_schema.ConnectionString).Options);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private Validator Make(string json, RuleSet rules)
    {
        using var document = JsonDocument.Parse(json);
        var validator = Validator.Make(ValidationArray.FromJson(document.RootElement), rules);
        validator.SetPresenceVerifier(new EfPresenceVerifier(_db));
        return validator;
    }

    [Fact]
    public void Unique_CountsTheRow_AndIgnoresTheGivenId()
    {
        Assert.Equal(["The slug has already been taken."], Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Errors.Get("slug"));
        Assert.True(Make("""{"slug":"brand-new"}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Passes());
        var id = _db.Posts.Single(p => p.Slug == "hello-laranet").Id;
        Assert.True(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = [Rule.Unique("posts", "slug").Ignore(id)] }).Passes());
        Assert.True(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = $"unique:posts,slug,{id}" }).Passes());
        // The column defaults to the attribute's name.
        Assert.False(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = "unique:posts" }).Passes());
    }

    [Fact]
    public void Review_m1_UniqueOnAnArray_ComparesItsFirstScalar_AsLaravelsQueryBuilderBinds()
    {
        // Builder::where binds head(Arr::flatten($value)): "hello-laranet" exists, so the rule fails. Before the fix
        // the array's type name was compared and the rule passed.
        Assert.False(Make("""{"slug":["hello-laranet"]}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Passes());
        Assert.False(Make("""{"slug":{"a":"hello-laranet"}}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Passes());
        Assert.False(Make("""{"slug":[["hello-laranet"],"x"]}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Passes());
        Assert.True(Make("""{"slug":["brand-new","hello-laranet"]}""", new RuleSet { ["slug"] = "unique:posts,slug" }).Passes());
        // exists over an array counts the distinct values (array_unique compares strings).
        Assert.True(Make("""{"author":[1,"1",2]}""", new RuleSet { ["author"] = "exists:posts,author_id" }).Passes());
        Assert.False(Make("""{"author":[1,999]}""", new RuleSet { ["author"] = "exists:posts,author_id" }).Passes());
    }

    [Fact]
    public void EntityAndPropertyNames_MapToTheTableAndColumns()
    {
        Assert.False(Make("""{"s":"phase-2"}""", new RuleSet { ["s"] = [Rule.Unique<PostEntity>("Slug")] }).Passes());
        Assert.True(Make("""{"author":1}""", new RuleSet { ["author"] = [Rule.Exists<PostEntity>("AuthorId")] }).Passes());
        Assert.True(Make("""{"author":"2"}""", new RuleSet { ["author"] = "exists:posts,author_id" }).Passes());
    }

    [Fact]
    public void Exists_WithWhereClauses_AndArrays()
    {
        Assert.True(Make("""{"slug":"draft-welcome"}""", new RuleSet { ["slug"] = [Rule.Exists("posts", "slug").Where("status", PostStatus.Draft)] }).Passes());
        Assert.False(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = [Rule.Exists("posts", "slug").Where("status", PostStatus.Draft)] }).Passes());
        Assert.True(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = "exists:posts,slug,status,!draft" }).Passes());
        Assert.True(Make("""{"slug":"hello-laranet"}""", new RuleSet { ["slug"] = [Rule.Exists("posts", "slug").WhereNotNull("published_at_utc")] }).Passes());
        Assert.True(Make("""{"slugs":["hello-laranet","phase-2","phase-2"]}""", new RuleSet { ["slugs"] = "array|exists:posts,slug" }).Passes());
        Assert.False(Make("""{"slugs":["hello-laranet","nope"]}""", new RuleSet { ["slugs"] = "array|exists:posts,slug" }).Passes());
        Assert.Equal(["The selected slugs.1 is invalid."],
            Make("""{"slugs":["hello-laranet","nope"]}""", new RuleSet { ["slugs.*"] = "exists:posts,slug" }).Errors.Get("slugs.1"));
    }

    [Fact]
    public void AValueThatIsNotTheColumnsType_CountsNoRows()
    {
        Assert.False(Make("""{"id":"abc"}""", new RuleSet { ["id"] = "exists:posts,id" }).Passes());
        Assert.True(Make("""{"id":"abc"}""", new RuleSet { ["id"] = "unique:posts,id" }).Passes());
    }

    [Fact]
    public void NamesAreQuotedIdentifiers_NeverSql()
    {
        Assert.Equal("\"posts\"", EfPresenceVerifier.QuoteIdentifier("posts"));
        Assert.Equal("\"auth\".\"users\"", EfPresenceVerifier.QuoteIdentifier("auth.users"));
        Assert.Equal("\"a\"\"b\"", EfPresenceVerifier.QuoteIdentifier("a\"b"));
        var hostile = Make("""{"x":"1"}""", new RuleSet { ["x"] = [Rule.Exists("posts\" WHERE 1=1; DROP TABLE posts; --", "id")] });
        Assert.Throws<PostgresException>(() => hostile.Passes());
        Assert.True(_db.Posts.Any());
    }

    [Fact]
    public void APrefix_IsTheConnectionWhenConfigured_ElseTheSchema()
    {
        var schema = new NpgsqlConnectionStringBuilder(_schema.ConnectionString).SearchPath!;
        Assert.True(Make("""{"s":"phase-2"}""", new RuleSet { ["s"] = $"exists:{schema}.posts,slug" }).Passes());
        Assert.Throws<PostgresException>(() => Make("""{"s":"phase-2"}""", new RuleSet { ["s"] = "exists:no_such_schema.posts,slug" }).Passes());
        var named = Validator.Make(new ValidationArray { }, new RuleSet { ["s"] = "exists:pgsql.posts,slug" });
        named.Data.Set("s", "phase-2");
        named.SetPresenceVerifier(new EfPresenceVerifier(_db, "pgsql"));
        Assert.True(named.Passes());
    }
}
