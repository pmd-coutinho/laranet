using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Localization;

/// <summary>
/// Used by generated dispatchers (M14): request validation with messages in the request's locale. A form that
/// implements <see cref="ILocalizedFormRequest"/> gets the request's <see cref="ValidationMessages"/>; the binding
/// messages (required, not a number, repeated, ...) come from <c>validation.json</c>. With no
/// <see cref="Translator"/> registered, every message is the literal English text the dispatcher passes, as before M14.
/// Only the failure path reads lines; a valid request does no lookup beyond resolving the translator for a
/// localized form.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class LocalizedValidation
{
    /// <summary><see cref="FormRequest.Validate{T}(T)"/> with the request's messages.</summary>
    public static Response? Validate<T>(T payload, Request request)
    {
        if (payload is null)
            return FormRequest.InvalidJson;
        if (payload is IFormRequest form && Run(form, request) is { Count: > 0 } errors)
            return Response.ValidationFailed(errors);
        return null;
    }

    /// <summary><see cref="FormRequest.Validate{T}(T, out Dictionary{string, string[]})"/> with the request's messages.</summary>
    public static Response? Validate<T>(T payload, Request request, out Dictionary<string, string[]>? errors)
    {
        errors = null;
        if (payload is null)
            return FormRequest.InvalidJson;
        if (payload is IFormRequest form && Run(form, request) is { Count: > 0 } validateErrors)
            errors = validateErrors;
        return null;
    }

    /// <summary><see cref="QueryBinding.Validate"/> with the request's messages.</summary>
    public static Response? ValidateQuery(IFormRequest query, Request request, Dictionary<string, string[]>? bindingErrors)
        => ValidateAndMerge(query, request, bindingErrors) is { } errors ? QueryBinding.Failed(errors) : null;

    /// <summary><see cref="QueryBinding.ValidateAndMerge"/> with the request's messages.</summary>
    public static Dictionary<string, string[]>? ValidateAndMerge(IFormRequest query, Request request, Dictionary<string, string[]>? bindingErrors)
    {
        var errors = Run(query, request);
        if (errors is not { Count: > 0 })
            return bindingErrors;
        if (bindingErrors is null)
            return errors;
        var merged = new Dictionary<string, string[]>(errors, StringComparer.Ordinal);
        foreach (var (key, messages) in bindingErrors)
            merged[key] = messages;
        return merged;
    }

    /// <summary>
    /// Runs <paramref name="form"/>'s validation with the request's messages when it is localized and a translator is
    /// registered; otherwise its <see cref="IFormRequest.Validate"/>, so a form keeps its own English messages in an
    /// app without a translator.
    /// </summary>
    public static Dictionary<string, string[]>? Run(IFormRequest form, Request request)
    {
        ArgumentNullException.ThrowIfNull(form);
        // M24: authorize() runs inside the validation paths below, after PrepareForValidation and before the rules, as
        // Laravel's validateResolved() orders them; a denial throws AuthorizationException.
        // P4: a form whose Rules() the generator proved constant runs its compiled plan without calling Rules().
        if (Validation.FormValidation.TryRunConstant(form, request, ValidationMessages.For, out var constantErrors))
            return constantErrors;
        // M15: a form with Rules() / Rules(Request) runs them first, with the request's messages (English without a translator).
        if (form.Rules(request) is { } rules)
            return Validation.FormValidation.RunWithRules(form, rules, ValidationMessages.For(request), request);
        Validation.FormValidation.Authorize(form, request);
        return form is ILocalizedFormRequest localized && RequestLocalization.TranslatorOf(request) is { } translator
            ? localized.Validate(new ValidationMessages(translator, request.CurrentLocale()))
            : form.Validate();
    }

    /// <summary>
    /// <see cref="FormRequiredMembers.Add"/> with <c>validation.required</c> in the request's locale (and the
    /// <c>custom</c> and <c>attributes</c> sections). Validate()'s message for the key still wins.
    /// </summary>
    public static void AddRequired(FormRequiredMembers members, Dictionary<string, string[]> errors, int index, Request request)
    {
        ArgumentNullException.ThrowIfNull(members);
        if (RequestLocalization.TranslatorOf(request) is null)
        {
            members.Add(errors, index);
            return;
        }
        var name = members.JsonName(index);
        if (!errors.ContainsKey(name))
            errors[name] = [ValidationMessages.For(request).Get("required", name)];
    }

    /// <summary>
    /// A binding message. <paramref name="english"/> is the text without a translator. With one, the message is
    /// Laravel's rule line <c>validation.{rule}</c> when <paramref name="line"/> is null, else the LaraNet line
    /// <paramref name="line"/> (<c>validation.binding.integer</c>); a <c>validation.custom.{attribute}.{rule}</c> line wins
    /// in both cases.
    /// </summary>
    public static string Message(Request request, string english, string rule, string? line, string attribute, string? replaceName = null, string? replaceValue = null)
    {
        if (RequestLocalization.TranslatorOf(request) is null)
            return english;
        var messages = ValidationMessages.For(request);
        ReadOnlySpan<(string Name, object? Value)> replace = replaceName is null ? default : [(replaceName, replaceValue)];
        return line is null ? messages.Get(rule, attribute, replace) : messages.Line(line, rule, attribute, english, replace);
    }

    /// <summary>
    /// <see cref="QueryBinding.TryGet"/> whose repeated-key message is <c>validation.binding.repeated</c>, read only
    /// when the key is repeated.
    /// </summary>
    public static bool TryGetQuery(Request request, string key, string repeatedMessage, ref Dictionary<string, string[]>? errors, [NotNullWhen(true)] out string? value)
    {
        var values = request.QueryValues(key);
        switch (values.Count)
        {
            case 0:
                value = null;
                return false;
            case 1:
                value = values[0] ?? string.Empty;
                return true;
            default:
                QueryBinding.AddError(ref errors, key, Repeated(request, key, repeatedMessage));
                value = null;
                return false;
        }
    }

    /// <summary><see cref="Web.FormBinding.TryGet"/> with the localized repeated-key message.</summary>
    public static bool TryGetForm(Request request, IFormCollection form, string key, string repeatedMessage, ref Dictionary<string, string[]>? errors, [NotNullWhen(true)] out string? value)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (!form.TryGetValue(key, out var values) || values.Count == 0)
        {
            value = null;
            return false;
        }
        if (values.Count > 1)
        {
            QueryBinding.AddError(ref errors, key, Repeated(request, key, repeatedMessage));
            value = null;
            return false;
        }
        value = values[0] ?? string.Empty;
        return true;
    }

    private static string Repeated(Request request, string key, string english)
        => Message(request, english, "repeated", "validation.binding.repeated", key);
}
