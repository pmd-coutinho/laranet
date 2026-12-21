using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Notifications;

namespace LaraNet.Telescope.Watchers;

/// <summary>Watches sent mail via <see cref="MessageSent"/>, capturing HTML preview and raw RFC 5322 <c>.eml</c>.</summary>
public sealed class MailWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Mail)
            return;

        events.Listen<MessageSent>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var msg = e.Sent.Original;
            var toArr = new JsonArray();
            var ccArr = new JsonArray();
            var bccArr = new JsonArray();
            var fromArr = new JsonArray();
            var replyToArr = new JsonArray();
            var tags = new List<string>();

            foreach (var a in msg.From) fromArr.Add((JsonNode?)JsonValue.Create(a.Email));
            foreach (var a in msg.ReplyTo) replyToArr.Add((JsonNode?)JsonValue.Create(a.Email));
            foreach (var a in msg.To) { toArr.Add((JsonNode?)JsonValue.Create(a.Email)); tags.Add(a.Email); }
            foreach (var a in msg.Cc) { ccArr.Add((JsonNode?)JsonValue.Create(a.Email)); tags.Add(a.Email); }
            foreach (var a in msg.Bcc) { bccArr.Add((JsonNode?)JsonValue.Create(a.Email)); tags.Add(a.Email); }

            var mailableName = e.Mailable?.GetType().FullName ?? e.Mailable?.GetType().Name ?? string.Empty;
            if (!string.IsNullOrEmpty(mailableName))
                tags.Add(mailableName);

            var content = new JsonObject
            {
                ["mailable"] = mailableName,
                ["queued"] = e.Mailable is IShouldQueue,
                ["from"] = fromArr,
                ["replyTo"] = replyToArr,
                ["to"] = toArr,
                ["cc"] = ccArr,
                ["bcc"] = bccArr,
                ["subject"] = msg.Subject ?? string.Empty,
                ["html"] = msg.HtmlBody ?? msg.TextBody ?? string.Empty,
                ["raw"] = e.Sent.Raw,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Mail, content).WithTags(tags));
        });
    }

    public void Dispose() { }
}

/// <summary>Watches sent notifications via <see cref="NotificationSent"/>.</summary>
public sealed class NotificationWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Notification)
            return;

        events.Listen<NotificationSent>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var notifName = e.Notification.GetType().FullName ?? e.Notification.GetType().Name;
            var notifiableName = e.Notifiable.GetType().FullName ?? e.Notifiable.GetType().Name;

            var content = new JsonObject
            {
                ["notification"] = notifName,
                ["queued"] = e.Notification is IShouldQueue,
                ["notifiable"] = notifiableName,
                ["channel"] = e.Channel,
                ["response"] = e.Response?.ToString(),
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Notification, content)
                .WithTag(notifName)
                .WithTag(notifiableName));
        });
    }

    public void Dispose() { }
}

/// <summary>Watches authorization gate checks via <see cref="GateEvaluated"/>.</summary>
public sealed class GateWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Gate.Enabled)
            return;

        events.Listen<GateEvaluated>(e =>
        {
            if (!telescope.IsRecording)
                return;

            if (string.Equals(e.Ability, "viewTelescope", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.Ability, "viewPulse", StringComparison.OrdinalIgnoreCase))
                return;

            if (telescope.Options.Watchers.Gate.IgnoreAbilities.Contains(e.Ability, StringComparer.OrdinalIgnoreCase))
                return;

            var args = new JsonArray();
            foreach (var arg in e.Arguments)
                args.Add((JsonNode?)JsonValue.Create(arg?.ToString()));

            var content = new JsonObject
            {
                ["ability"] = e.Ability,
                ["result"] = e.Result?.IsAllowed == true ? "allowed" : "denied",
                ["message"] = e.Result?.Message ?? string.Empty,
                ["arguments"] = args,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Gate, content).WithTag(e.Ability));
        });
    }

    public void Dispose() { }
}

/// <summary>Watches application events via <see cref="EventDispatcher.ListenToAll(Action{object}, Func{Type, bool}?)"/>.</summary>
public sealed class EventWatcher : ITelescopeWatcher
{
    private static bool IsFrameworkEventType(Type type)
    {
        var fullName = type.FullName;
        if (fullName is null)
            return false;
        return fullName.StartsWith("LaraNet.Telescope.", StringComparison.Ordinal) ||
               fullName.StartsWith("LaraNet.Core.", StringComparison.Ordinal) ||
               fullName.StartsWith("LaraNet.Data.", StringComparison.Ordinal) ||
               fullName.StartsWith("LaraNet.Mail.", StringComparison.Ordinal);
    }

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Event.Enabled)
            return;

        events.ListenToAll(evt =>
        {
            if (!telescope.IsRecording)
                return;

            var type = evt.GetType();
            var name = evt is StringEvent se ? se.Name : (type.FullName ?? type.Name);

            // Never recurse on Telescope events or framework events when IgnoreFrameworkEvents is true.
            if (name.StartsWith("LaraNet.Telescope.", StringComparison.Ordinal))
                return;

            if (telescope.Options.IgnoreFrameworkEvents &&
                (name.StartsWith("LaraNet.Core.", StringComparison.Ordinal) ||
                 name.StartsWith("LaraNet.Data.", StringComparison.Ordinal) ||
                 name.StartsWith("LaraNet.Mail.", StringComparison.Ordinal) ||
                 name.StartsWith("eloquent.", StringComparison.Ordinal)))
                return;

            if (GlobMatcher.MatchesAny(telescope.Options.Watchers.Event.Ignore, name))
                return;

            if (telescope.Buffer.IsFull)
            {
                telescope.Buffer.RecordDrop();
                return;
            }

            var content = new JsonObject
            {
                ["name"] = name,
                ["payload"] = evt.ToString(),
                ["broadcast"] = false,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Event, content).WithTag(name));
        },
        typeFilter: type =>
        {
            if (type == typeof(StringEvent))
                return true;
            if (type.FullName?.StartsWith("LaraNet.Telescope.", StringComparison.Ordinal) == true)
                return false;
            return !telescope.Options.IgnoreFrameworkEvents || !IsFrameworkEventType(type);
        });
    }

    public void Dispose() { }
}
