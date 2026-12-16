using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using Publishing.App.App.Broadcasting;
using Publishing.App.App.Http.InertiaPages;
using Publishing.App.App.Http.Views;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers.Vue;

/// <summary>
/// M12: the live page. <c>latest</c> is an Inertia live prop on the public <c>posts</c> channel (a publish pushes the
/// new list in the event), <c>drafts</c> a deferred live prop on the author's private channel (a save makes the page
/// reload it), and the page joins the <c>posts.live</c> presence channel with Echo to show who else is reading.
/// </summary>
public sealed class InertiaLiveController
{
    [Get("/inertia/live")]
    public ValueTask<Response> Index(Request request, PublishingDbContext db)
    {
        var author = request.GetUser<AuthenticatedAuthor>();
        var drafts = Inertia.Defer<IReadOnlyList<DraftRow>?>(async ct => author is null ? null : await LivePosts.DraftsAsync(db, author.Id, ct).ConfigureAwait(false));
        return Inertia.Render(request, new PostsLivePage
        {
            Latest = Inertia.Live(ct => LivePosts.LatestAsync(db, ct), on: PostPublished.Name, channel: "posts"),
            Drafts = author is null ? drafts : drafts.Live(on: DraftSaved.Name, channel: new PrivateChannel(DraftsChannel.For(author.Id))),
        });
    }
}
