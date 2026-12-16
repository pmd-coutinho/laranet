using LaraNet.Data.Factories;
using LaraNet.Data.Seeding;
using Publishing.Data;

namespace LaraNet.Tests.Testing;

// M19: model factories for the sample's EF Core entities. Each declares only Definition and its states; the source
// generator writes New(), the relation methods (ForAuthor, HasPosts, HasPostEvents...) and the DbContext lookup.

/// <summary>Authors (Laravel's <c>UserFactory</c>).</summary>
public sealed partial class AuthorFactory : Factory<AuthorEntity, AuthorFactory>
{
    protected override void Definition(AuthorEntity author, FactoryContext f)
    {
        author.Name = f.Fake.Name();
        author.Email = f.Fake.Email();
    }
}

/// <summary>Posts: drafts by a new author unless told otherwise.</summary>
public sealed partial class PostFactory : Factory<PostEntity, PostFactory>
{
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Laravel: 'author_id' => Author::factory() in the definition.
    protected override PostFactory Configure() => ForAuthor();

    protected override void Definition(PostEntity post, FactoryContext f)
    {
        post.Slug = f.Fake.Slug();
        post.Title = f.Fake.Sentence(4);
        post.Body = f.Fake.Paragraph(2);
        post.Status = PostStatus.Draft;
        post.CreatedAtUtc = Epoch.AddMinutes(f.Index);
    }

    public PostFactory Published() => State(post =>
    {
        post.Status = PostStatus.Published;
        post.PublishedAtUtc = post.CreatedAtUtc.AddHours(1);
    });
}

/// <summary>Post events.</summary>
public sealed partial class PostEventFactory : Factory<PostEventEntity, PostEventFactory>
{
    protected override PostEventFactory Configure() => ForPost();

    protected override void Definition(PostEventEntity e, FactoryContext f)
    {
        // (post_id, event_type) is unique.
        e.EventType = $"post.event.{f.Fake.Unique()}";
        e.OccurredAtUtc = PostFactory.Epoch.AddDays(1);
    }
}

/// <summary>The sample's canonical authors and posts, through the seeder API (Laravel's <c>DatabaseSeeder</c>).</summary>
public sealed class PublishingSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        await CallAsync<AuthorSeeder>(ct);
        await CallOnceAsync<AuthorSeeder>(ct); // already ran: skipped
        await CallAsync<PostSeeder>(ct);
    }
}

public sealed class AuthorSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        var db = Db<PublishingDbContext>();
        db.Authors.AddRange(PostDatabaseInitializer.CanonicalSeedAuthors.Select(static a => new AuthorEntity { Name = a.Name, Email = a.Email }));
        await db.SaveChangesAsync(ct);
    }
}

public sealed class PostSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        var ada = Db<PublishingDbContext>().Authors.Single(a => a.Email == "ada@laranet.dev");
        await PostFactory.New().ForAuthor(ada).Published().Count(3).CreateAsync(Db<PublishingDbContext>(), ct: ct);
    }
}
