using System;

namespace LaraNet.Generators.Views;

/// <summary>
/// M18: Laravel's mail component namespace. <c>&lt;x-mail::button&gt;</c> is the view <c>vendor.mail.html.button</c> in
/// a mail's HTML part and <c>vendor.mail.text.button</c> in its text part, as Laravel renders one Markdown view with
/// the <c>mail</c> namespace pointed at <c>html/</c> and then at <c>text/</c>. A view that uses them is compiled twice:
/// the second class, <c>{Class}_MailText</c>, is its text twin. Packages ship default views (the LaraNet.Mail
/// components) under a <c>laranet-defaults</c> folder; an application view with the same name replaces one, as a
/// published vendor view does.
/// </summary>
internal static class MailViews
{
    public const string Prefix = "mail::";
    public const string HtmlRoot = "vendor.mail.html.";
    public const string TextRoot = "vendor.mail.text.";
    public const string NotificationEmail = "vendor.notifications.email";
    public const string TwinSuffix = "_MailText";

    public static bool IsMailComponent(string viewName)
        => viewName.StartsWith(HtmlRoot, StringComparison.Ordinal) || viewName.StartsWith(TextRoot, StringComparison.Ordinal);

    public static bool IsPackageDefault(string path)
        => path.Replace('\\', '/').IndexOf("/laranet-defaults/", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>The view a component tag names: <c>mail::button</c> in the given variant, or <c>components.{tag}</c>.</summary>
    public static string ComponentView(string tag, string variant)
        => tag.StartsWith(Prefix, StringComparison.Ordinal)
            ? "vendor.mail." + variant + "." + tag.Substring(Prefix.Length)
            : "components." + tag;

    /// <summary>The variant a template's own <c>&lt;x-mail::&gt;</c> tags resolve to.</summary>
    public static string VariantOf(string viewName)
        => viewName.StartsWith(TextRoot, StringComparison.Ordinal) ? "text" : "html";

    /// <summary>The text after a closing <c>&lt;/x-mail::...&gt;</c> tag, without its first line break.</summary>
    public static bool EatsNewlineAfter(string tag, string text, out string rest)
    {
        rest = text;
        if (!tag.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        if (text.StartsWith("\r\n", StringComparison.Ordinal))
            rest = text.Substring(2);
        else if (text.StartsWith("\n", StringComparison.Ordinal))
            rest = text.Substring(1);
        else
            return false;
        return true;
    }
}
