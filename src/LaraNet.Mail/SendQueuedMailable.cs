using System.Text.Json;
using LaraNet.Core.Queue;

namespace LaraNet.Mail;

/// <summary>
/// Laravel's <c>SendQueuedMailable</c>: the job a queued mailable travels in. Its payload holds the mailable's own
/// properties (written by the code the source generator made for the mailable class) and the state set through the
/// fluent methods: mailer, recipients, subject, locale, tags, metadata, attachments.
/// </summary>
public sealed class SendQueuedMailable : Job, IShouldQueue
{
    public SendQueuedMailable(Mailable mailable) => Mailable = mailable ?? throw new ArgumentNullException(nameof(mailable));

    public Mailable Mailable { get; }

    public override int? Tries => Mailable.Tries;

    public override int? Timeout => Mailable.Timeout;

    public override int? MaxExceptions => Mailable.MaxExceptions;

    public override int[]? Backoff => Mailable.Backoff;

    public override DateTimeOffset? RetryUntil => Mailable.RetryUntil;

    /// <summary>The mailable's class, as Laravel's <c>displayName()</c>.</summary>
    public override string DisplayName => Mailable.GetType().FullName ?? Mailable.GetType().Name;

    /// <summary>The job's queue name.</summary>
    public const string JobName = "LaraNet.Mail.SendQueuedMailable";

    internal static readonly QueueableDescriptor Descriptor = new(
        typeof(SendQueuedMailable),
        JobName,
        QueueableKind.Job,
        write: static (w, o) =>
        {
            var job = (SendQueuedMailable)o;
            w.WritePropertyName("mailable");
            QueueJson.WriteDescribedValue(w, job.Mailable);
            job.Mailable.WriteState(w);
        },
        read: static async (e, context) =>
        {
            var mailable = (Mailable)await QueueJson.ReadDescribedValueAsync(e.GetProperty("mailable"), context).ConfigureAwait(false);
            mailable.ReadState(e);
            return new SendQueuedMailable(mailable);
        },
        handle: static async (o, context) =>
        {
            var job = (SendQueuedMailable)o;
            var manager = context.Service<IMailManager>();
            await manager.Mailer(job.Mailable.MailerName).SendNowAsync(job.Mailable, context.CancellationToken).ConfigureAwait(false);
        },
        failed: static (o, context) =>
        {
            var job = (SendQueuedMailable)o;
            job.Mailable.Failed(context.Exception ?? new InvalidOperationException("The queued mail failed."));
            return ValueTask.CompletedTask;
        });

    private static int s_registered;

    /// <summary>Registers the job with M16's queue (once; <c>AddMail</c> calls it).</summary>
    public static void Register()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
            QueueRegistry.Register(Descriptor);
    }
}

public abstract partial class Mailable
{
    /// <summary>Writes the state set through the fluent methods (Laravel serializes these properties with the mailable).</summary>
    internal void WriteState(Utf8JsonWriter w)
    {
        if (_notQueueable is { } method)
        {
            throw new InvalidOperationException(
                $"{GetType().Name}.{method}(...) was called outside Build(), Content() or Envelope(), so it cannot be queued: a view or callback is not stored in the payload. Set it in Content() or Build(), which run again on the worker, or send the mail now.");
        }
        QueueJson.WriteString(w, "mailer", _mailer);
        QueueJson.WriteString(w, "html", _html);
        WriteAddresses(w, "from", _from);
        WriteAddresses(w, "to", _to);
        WriteAddresses(w, "cc", _cc);
        WriteAddresses(w, "bcc", _bcc);
        WriteAddresses(w, "replyTo", _replyTo);
        QueueJson.WriteString(w, "subject", _subject);
        QueueJson.WriteString(w, "locale", _locale);
        QueueJson.WriteString(w, "theme", Theme);
        if (_priority is { } priority)
            w.WriteNumber("priority", priority);
        if (_tags.Count > 0)
        {
            w.WriteStartArray("tags");
            foreach (var tag in _tags)
                w.WriteStringValue(tag);
            w.WriteEndArray();
        }
        if (_metadata.Count > 0)
        {
            w.WriteStartObject("metadata");
            foreach (var (key, value) in _metadata)
                w.WriteString(key, value);
            w.WriteEndObject();
        }
        if (_attachments.Count > 0)
        {
            w.WriteStartArray("attachments");
            foreach (var attachment in _attachments)
            {
                // A versioned, explicit kind: a storage reference must never come back as an OS path.
                w.WriteStartObject();
                w.WriteNumber("v", AttachmentPayloadVersion);
                if (attachment.IsStorage)
                {
                    w.WriteString("kind", "storage");
                    QueueJson.WriteString(w, "disk", attachment.StorageDisk);
                    w.WriteString("path", attachment.Path);
                }
                else if (attachment.Path is { } path)
                {
                    w.WriteString("kind", "file");
                    w.WriteString("path", path);
                }
                else
                {
                    w.WriteString("kind", "data");
                    w.WriteBase64String("data", attachment.Data!().Span);
                }
                QueueJson.WriteString(w, "as", attachment.Name);
                QueueJson.WriteString(w, "mime", attachment.Mime);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
    }

    internal void ReadState(JsonElement e)
    {
        _mailer = QueueJson.ReadString(e, "mailer");
        _html = QueueJson.ReadString(e, "html");
        ReadAddresses(e, "from", _from);
        ReadAddresses(e, "to", _to);
        ReadAddresses(e, "cc", _cc);
        ReadAddresses(e, "bcc", _bcc);
        ReadAddresses(e, "replyTo", _replyTo);
        _subject = QueueJson.ReadString(e, "subject");
        _locale = QueueJson.ReadString(e, "locale");
        Theme = QueueJson.ReadString(e, "theme");
        _priority = e.TryGetProperty("priority", out var priority) && priority.ValueKind == JsonValueKind.Number ? priority.GetInt32() : null;
        if (e.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            _tags.AddRange(tags.EnumerateArray().Select(static t => t.GetString() ?? string.Empty));
        if (e.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in metadata.EnumerateObject())
                _metadata[property.Name] = property.Value.GetString() ?? string.Empty;
        }
        if (e.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in attachments.EnumerateArray())
            {
                var attachment = ReadAttachment(item);
                if (QueueJson.ReadString(item, "as") is { } name)
                    attachment.As(name);
                if (QueueJson.ReadString(item, "mime") is { } mime)
                    attachment.WithMime(mime);
                _attachments.Add(attachment);
            }
        }
    }

    /// <summary>The queued attachment format: <c>{"v":1,"kind":"file"|"data"|"storage", ...}</c>.</summary>
    private const int AttachmentPayloadVersion = 1;

    private static Attachment ReadAttachment(JsonElement item)
    {
        var kind = QueueJson.ReadString(item, "kind");
        var version = item.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        if (kind is null || version != AttachmentPayloadVersion)
        {
            throw new InvalidOperationException(
                "A queued mail attachment has no versioned kind; it was queued by an older LaraNet that did not record whether its path is a file or a storage disk path. Dispatch the mail again.");
        }
        string Required(string name) => QueueJson.ReadString(item, name)
            ?? throw new InvalidOperationException($"A queued \"{kind}\" mail attachment is missing \"{name}\".");
        return kind switch
        {
            "storage" => Attachment.FromStorageDisk(QueueJson.ReadString(item, "disk"), Required("path")),
            "file" => Attachment.FromPath(Required("path")),
            "data" => Attachment.FromData(Convert.FromBase64String(Required("data"))),
            _ => throw new InvalidOperationException($"A queued mail attachment has the unknown kind \"{kind}\"."),
        };
    }

    private static void WriteAddresses(Utf8JsonWriter w, string name, List<Address> addresses)
    {
        if (addresses.Count == 0)
            return;
        w.WriteStartArray(name);
        foreach (var address in addresses)
        {
            w.WriteStartObject();
            w.WriteString("address", address.Email);
            QueueJson.WriteString(w, "name", address.Name);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void ReadAddresses(JsonElement e, string name, List<Address> addresses)
    {
        if (!e.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in array.EnumerateArray())
            addresses.Add(new Address(item.GetProperty("address").GetString()!, QueueJson.ReadString(item, "name")));
    }
}
