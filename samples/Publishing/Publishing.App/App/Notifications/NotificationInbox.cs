using System.Buffers;
using System.Globalization;
using System.Text.Json;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;

namespace Publishing.App.App.Notifications;

/// <summary>
/// M18: the signed-in author's database notifications (Laravel's <c>$user->notifications</c> and
/// <c>$notification->markAsRead()</c>), as JSON in the shape of Laravel's <c>DatabaseNotification::toArray()</c>.
/// Behind <c>AuthorAuthenticationMiddleware</c>.
/// </summary>
public static class NotificationInbox
{
    /// <summary><c>GET api/v1/me/notifications</c>: newest first; <c>?unread=1</c> keeps the unread ones.</summary>
    public static async ValueTask<Response> Index(IServiceProvider services, Request request)
    {
        if (request.GetUser<AuthenticatedAuthor>() is not { } user)
            return Response.Unauthorized();
        var store = services.GetRequiredService<DatabaseNotifications>();
        var author = new Author(user.Id, user.Name, user.Email);
        var rows = request.Query("unread") is "1" or "true"
            ? await store.UnreadAsync(author).ConfigureAwait(false)
            : await store.ForAsync(author).ConfigureAwait(false);
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var row in rows)
                Write(json, row);
            json.WriteEndArray();
        }
        return Response.Utf8(buffer.WrittenMemory.ToArray(), "application/json");
    }

    /// <summary><c>POST api/v1/me/notifications/{id}/read</c>: marks one of the author's notifications as read.</summary>
    public static async ValueTask<Response> MarkAsRead(IServiceProvider services, Request request)
    {
        if (request.GetUser<AuthenticatedAuthor>() is not { } user)
            return Response.Unauthorized();
        var store = services.GetRequiredService<DatabaseNotifications>();
        var id = request.RouteParam("id") ?? string.Empty;
        var row = await store.FindAsync(id).ConfigureAwait(false);
        var author = new Author(user.Id, user.Name, user.Email);
        if (row is null || row.NotifiableType != ((INotifiable)author).NotifiableType || row.NotifiableId != author.NotifiableKey)
            return Response.NotFound();
        await store.MarkAsReadAsync(id).ConfigureAwait(false);
        return Response.Empty();
    }

    private static void Write(Utf8JsonWriter json, DatabaseNotification row)
    {
        json.WriteStartObject();
        json.WriteString("id", row.Id);
        json.WriteString("type", row.Type);
        json.WriteString("notifiable_type", row.NotifiableType);
        json.WriteString("notifiable_id", row.NotifiableId);
        json.WritePropertyName("data");
        row.Data.WriteTo(json);
        if (row.ReadAt is { } readAt)
            json.WriteString("read_at", Timestamp(readAt));
        else
            json.WriteNull("read_at");
        json.WriteString("created_at", Timestamp(row.CreatedAt));
        json.WriteString("updated_at", Timestamp(row.UpdatedAt));
        json.WriteEndObject();
    }

    // Laravel's default date serialization: ISO 8601 in UTC with microseconds.
    private static string Timestamp(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}
