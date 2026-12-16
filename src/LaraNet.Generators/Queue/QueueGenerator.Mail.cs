using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace LaraNet.Generators.Queue;

// M18: mailables and notifications are queued as payload data (SendQueuedMailable, SendQueuedNotifications), so
// their public properties get the same compiled serializer jobs do. Their problems report under LN280–LN286, the
// mail block, instead of the queue numbers they share a check with.
public sealed partial class QueueGenerator
{
    private const string MailableType = "LaraNet.Mail.Mailable";
    private const string NotificationType = "LaraNet.Notifications.Notification";
    private const string MailableKind = "mailable";
    private const string NotificationKind = "notification";
    private const string MailCategory = "LaraNet.Mail";

    private static string? MailKind(INamedTypeSymbol symbol)
        => InheritsFrom(symbol, MailableType) ? MailableKind : InheritsFrom(symbol, NotificationType) ? NotificationKind : null;

    /// <summary>Queue diagnostic id → mail diagnostic id.</summary>
    private static readonly Dictionary<string, string> MailIds = new(StringComparer.Ordinal)
    {
        ["LN220"] = "LN280",
        ["LN224"] = "LN281",
        ["LN225"] = "LN282",
        ["LN226"] = "LN283",
        ["LN227"] = "LN284",
        ["LN230"] = "LN285",
        ["LN231"] = "LN286",
    };

    /// <summary>
    /// A mailable or notification that is not <c>IShouldQueue</c> is queued only when the app asks (Mail.Queue), so its
    /// problems are not build errors: it gets a serializer when it can have one and none otherwise.
    /// </summary>
    private static bool QuietMail(TypeModel model) => model.Kind is MailableKind or NotificationKind && !model.Queued;

    private static bool MailQueued(INamedTypeSymbol symbol, string kind) => kind is MailableKind or NotificationKind && Implements(symbol, ShouldQueue);

    private static DiagnosticDescriptor UnsupportedPropertyFor(TypeModel model)
        => model.Kind is MailableKind or NotificationKind ? MailDescriptors.First(static d => d.Id == "LN281") : UnsupportedProperty;

    private static List<DiagInfo> MailDiagnostics(string kind, List<DiagInfo> diags)
    {
        if (kind is not (MailableKind or NotificationKind))
            return diags;
        return diags.Select(static d => MailIds.TryGetValue(d.Id, out var id) ? d with { Id = id } : d).ToList();
    }

    // A property, not a field: the queue's Descriptors table is built from it during static initialization, and
    // field initializers in different files of a partial class have no defined order.
    private static IEnumerable<DiagnosticDescriptor> MailDescriptors => new[]
    {
        MailError("LN280", "Mailable or notification is not accessible",
            "'{0}' must be public or internal, and not nested in a private type, so the generated queue serializer can reach it"),
        MailError("LN281", "Mailable or notification property cannot be queued",
            "The property '{0}.{1}' of type '{2}' cannot be queued: use a primitive, an enum, a model (IQueueableEntity<TKey>), or add [JsonSerializable(typeof({2}))] to a JsonSerializerContext in this project; mark it [JsonIgnore] if the mail does not need it after queueing"),
        MailError("LN282", "Mailable or notification has no usable constructor",
            "'{0}' needs one public constructor (or a parameterless one, or one marked [JsonConstructor]) to be rebuilt when it is queued"),
        MailError("LN283", "Constructor parameter has no property",
            "The constructor parameter '{1}' of '{0}' has no public property of the same name, so a queued '{0}' cannot be rebuilt"),
        MailError("LN284", "Generic mailables and notifications are not supported",
            "'{0}' is generic; mailables and notifications must be closed, non-generic classes"),
        MailError("LN285", "Unsupported model key",
            "The model '{0}' has a key of type '{1}'; models on a queued mailable or notification need an int, long, string or Guid key"),
        new DiagnosticDescriptor("LN286", "Get-only property is not queued",
            "'{0}.{1}' is a get-only auto-property with no constructor parameter, so its value is lost when the mail or notification is queued; add a setter or init accessor, or a constructor parameter named '{1}'",
            MailCategory, DiagnosticSeverity.Warning, isEnabledByDefault: true),
    };

    private static DiagnosticDescriptor MailError(string id, string title, string format)
        => new(id, title, format, MailCategory, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
