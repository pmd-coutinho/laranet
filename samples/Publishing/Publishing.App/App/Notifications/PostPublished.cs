using System.Text.Json.Nodes;
using LaraNet.Mail;
using LaraNet.Notifications;

namespace Publishing.App.App.Notifications;

/// <summary>
/// M18: the notification an author gets when their post is published: a mail (the default notification view) and a
/// row in the <c>notifications</c> table. Its id is the publication's outbox event id, so a retried delivery stores
/// one row (and, as in Laravel, may send the mail again: delivery is at least once).
/// </summary>
public sealed class PostPublished(int postId, string slug, string title, string url) : Notification, IMailNotification, IDatabaseNotification
{
    public int PostId { get; } = postId;

    public string Slug { get; } = slug;

    public string Title { get; } = title;

    public string Url { get; } = url;

    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail, NotificationChannels.Database];

    public MailMessage ToMail(INotifiable notifiable)
    {
        var mail = new MailMessage()
            .Subject(Lang.Get("Your post was published"))
            .Greet(Lang.Get("Hello :name!", ("name", (notifiable as Author)?.Name ?? string.Empty)))
            .Line(Lang.Get("\":title\" is now live.", ("title", Title)))
            .Action(Lang.Get("View post"), Url)
            .Line(Lang.Get("Thank you for writing."));

        if (!string.IsNullOrWhiteSpace(Id))
        {
            var eventId = Id;
            mail.WithMessage(mime =>
            {
                mime.MessageId = $"evt-{eventId}@pilot.laranet.local";
                mime.SetHeader("X-LaraNet-Event-Id", eventId);
            });
        }

        return mail;
    }

    public JsonObject ToDatabase(INotifiable notifiable) => new()
    {
        ["post_id"] = PostId,
        ["slug"] = Slug,
        ["title"] = Title,
        ["url"] = Url,
    };
}

/// <summary>A post's author as a notifiable (Laravel's <c>Notifiable</c> user): mail to their address, rows under their id.</summary>
public sealed record Author(int Id, string Name, string Email) : INotifiable, IMailRecipient
{
    /// <summary>The <c>notifiable_type</c> column, Laravel's morph class.</summary>
    public string NotifiableType => "Publishing.Data.AuthorEntity";

    public string? NotifiableKey => Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    string? IMailRecipient.Name => Name;
}
