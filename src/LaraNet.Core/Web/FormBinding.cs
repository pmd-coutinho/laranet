using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace LaraNet.Core.Web;

/// <summary>The outcome of reading a form: the fields and files, or the error response (413, 400) to return.</summary>
public readonly record struct FormReadResult(IFormCollection? Form, Response? Error);

/// <summary>
/// HTML form bodies (<c>application/x-www-form-urlencoded</c> and <c>multipart/form-data</c>) on web routes.
/// Parsing is ASP.NET Core's <c>FormFeature</c>, used directly on the request: it streams multipart files to a
/// temporary file past 64 KB and enforces the <see cref="WebOptions"/> limits. Over a limit is 413.
/// </summary>
public static class FormBinding
{
    private static readonly Response TooLarge = Response.Error("The request is too large.", 413).Freeze();
    private static readonly Response Malformed = Response.Error("The form could not be read.", 400).Freeze();

    /// <summary>415 response when a form-request with file uploads receives a non-form Content-Type.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static readonly Response UnsupportedMediaType = Response.Error("Unsupported Media Type.", 415).Freeze();

    /// <summary>
    /// True for a urlencoded or multipart body: the media type must match exactly, followed by nothing, parameters or
    /// whitespace, as ASP.NET Core's form reader requires (<c>application/x-www-form-urlencodedx</c> is not a form).
    /// Ordinal span checks: no parsing, no allocation.
    /// </summary>
    public static bool IsFormContentType(string? contentType)
        => IsMediaType(contentType, "application/x-www-form-urlencoded") || IsMediaType(contentType, "multipart/form-data");

    private static bool IsMediaType(string? contentType, string mediaType)
        => contentType is not null &&
           contentType.StartsWith(mediaType, StringComparison.OrdinalIgnoreCase) &&
           (contentType.Length == mediaType.Length || contentType[mediaType.Length] is ';' or ' ' or '\t');

    /// <summary>True when the request carries an HTML form body.</summary>
    public static bool HasFormContentType(Request request)
        => IsFormContentType(request.Raw is { } raw ? raw.ContentType : request.Header("Content-Type"));

    /// <summary>
    /// Used by generated dispatchers: a form-bindable <c>IFormRequest</c> is bound from the form on a web route.
    /// API routes keep JSON only, so their 415 for a form body does not change.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool IsWebForm(Request request) => request.WebState is not null && HasFormContentType(request);

    /// <summary>Reads the form once per request; later calls return the same fields.</summary>
    public static async ValueTask<FormReadResult> ReadAsync(Request request)
    {
        var options = request.WebState?.Options ?? (WebOptions?)request.Services?.GetService(typeof(WebOptions)) ?? new WebOptions();
        if (request.Raw is { } raw)
        {
            try
            {
                var form = await ReadRawAsync(raw, options, request.Aborted).ConfigureAwait(false);
                // M25: TrimStrings and ConvertEmptyStringsToNull. The transformed form replaces the cached one, so
                // every later reader (CSRF, the dispatcher, old input) sees the same values.
                if (Http.Middleware.RequestInput.Active(request) &&
                    Http.Middleware.RequestInput.Form(request, form) is var transformed && !ReferenceEquals(transformed, form) &&
                    raw.HttpContext.Features.Get<IFormFeature>() is { } feature)
                {
                    feature.Form = transformed;
                    form = transformed;
                }
                return new(form, null);
            }
            catch (Exception error) when (IsTooLarge(error))
            {
                return new(null, TooLarge);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException)
            {
                // InvalidOperationException: the form reader refused the content type (defence in depth).
                return new(null, Malformed);
            }
        }

        // A standalone test request (Request.Create): urlencoded only.
        if (request.WebState is { TestForm: { } cached })
            return new(cached, null);
        var testForm = await ReadTestFormAsync(request).ConfigureAwait(false);
        if (Http.Middleware.RequestInput.Active(request))
            testForm = Http.Middleware.RequestInput.Form(request, testForm);
        if (request.WebState is { } state)
            state.TestForm = testForm;
        return new(testForm, null);
    }

    /// <summary>The form when it can be read, otherwise null.</summary>
    public static async ValueTask<IFormCollection?> TryReadAsync(Request request)
        => HasFormContentType(request) ? (await ReadAsync(request).ConfigureAwait(false)).Form : null;

    /// <summary>
    /// Parses a live request's form with the web limits. The form feature caches the result, so the kernel's
    /// <c>_method</c> check, the CSRF check and the dispatcher share one parse.
    /// </summary>
    internal static Task<IFormCollection> ReadRawAsync(HttpRequest raw, WebOptions options, CancellationToken ct)
    {
        var features = raw.HttpContext.Features;
        if (features.Get<IFormFeature>() is not LimitedFormFeature)
        {
            if (features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size &&
                (size.MaxRequestBodySize is null || size.MaxRequestBodySize > options.MaxRequestBodyBytes))
                size.MaxRequestBodySize = options.MaxRequestBodyBytes;

            features.Set<IFormFeature>(new LimitedFormFeature(raw, new FormOptions
            {
                MultipartBodyLengthLimit = options.MaxFileBytes,
                ValueCountLimit = options.MaxFormValues,
                ValueLengthLimit = options.MaxFormValueLength,
                KeyLengthLimit = 1024,
                MultipartHeadersLengthLimit = 16 * 1024,
                BufferBodyLengthLimit = options.MaxRequestBodyBytes
            }));
        }
        return raw.ReadFormAsync(ct);
    }

    private static bool IsTooLarge(Exception error) => error switch
    {
        BadHttpRequestException bad => bad.StatusCode == StatusCodes.Status413PayloadTooLarge,
        // FormFeature reports a value, count or section limit as InvalidDataException with this wording.
        InvalidDataException data => data.Message.Contains("limit", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static async Task<IFormCollection> ReadTestFormAsync(Request request)
    {
        if (request.BodyStream is not { } body)
            return FormCollection.Empty;
        using var reader = new FormReader(body, Encoding.UTF8);
        return new FormCollection(await reader.ReadFormAsync(request.Aborted).ConfigureAwait(false));
    }

    /// <summary>
    /// Reads one form value for a generated binder. Same rules as the query string: a missing key leaves the
    /// member at its default, and a repeated key is a 422.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGet(
        IFormCollection form,
        string key,
        string repeatedMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out string? value)
    {
        if (!form.TryGetValue(key, out var values) || values.Count == 0)
        {
            value = null;
            return false;
        }
        if (values.Count > 1)
        {
            QueryBinding.AddError(ref errors, key, repeatedMessage);
            value = null;
            return false;
        }
        value = values[0] ?? string.Empty;
        return true;
    }

    /// <summary>
    /// Reads one uploaded file for a generated form-request binder. Names are parsed as PHP parses them and compared
    /// ordinally: a repeated <c>key</c> keeps the last file, as <c>$_FILES</c> does. Missing returns false (leaving the
    /// member null); files sent as an array under the key (<c>key[]</c>, <c>key[k]</c>, <c>key[a][b]</c>) produce a 422
    /// error with <paramref name="notAFileMessage"/> (Laravel's "The key field must be a file.") instead of being
    /// dropped, and a part PHP would skip (a malformed name, a <c>[]</c> with no integer key left) is a 422 naming it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFile(
        IFormCollection form,
        string key,
        string notAFileMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out IFormFile? file)
    {
        var parsed = ParseFiles(form, key, out var refused);
        if (refused is not null)
        {
            QueryBinding.AddError(ref errors, key, refused);
            file = null;
            return false;
        }
        switch (parsed?[key])
        {
            case IFormFile single:
                file = single;
                return true;
            case ValidationArray:
                // key[], key[k], key[a][b]: PHP gives an array, which Laravel's file rule refuses.
                QueryBinding.AddError(ref errors, key, notAFileMessage);
                break;
        }
        file = null;
        return false;
    }

    /// <summary>
    /// Reads one uploaded file as a <see cref="Validation.ValidationFile"/> for a generated form-request binder.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFile(
        IFormCollection form,
        string key,
        string notAFileMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out Validation.ValidationFile? file)
    {
        if (!TryGetFile(form, key, notAFileMessage, ref errors, out var formFile))
        {
            file = null;
            return false;
        }
        file = Validation.ValidationFile.FromFormFile(formFile);
        return true;
    }

    /// <summary>
    /// Reads zero or more uploaded files for a generated form-request binder, as PHP builds <c>$_FILES[key]</c>
    /// (Laravel's <c>$request->file(key)</c>): parts named <c>key[]</c> or <c>key[k]</c>, in PHP's array order. A
    /// later <c>key[k]</c> replaces an earlier one, and a plain <c>key</c> replaces the array, as in PHP; that last
    /// single file binds as a one-element collection. Names are compared ordinally, and whitespace before an index is
    /// dropped, as PHP's multipart reader does. A deeper name (<c>key[][x]</c>, <c>key[a][b]</c>) cannot be
    /// represented by a flat collection, and PHP skips a malformed name (<c>key[a]x</c>) or a <c>[]</c> with no
    /// integer key left: each is a 422 error naming the part, never a silent drop or a 500. Validation data and error keys use PHP's keys (<c>key.0</c>, <c>key.a</c>).
    /// Missing returns false (leaving the member null).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFiles(
        IFormCollection form,
        string key,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out IFormFile[]? files)
    {
        var list = CollectFiles(form, key, ref errors, out var keys);
        if (list is null)
        {
            files = null;
            return false;
        }
        files = Keyed(list.ToArray(), keys);
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="List{T}"/> for a generated form-request binder (see <see cref="TryGetFiles"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFileList(
        IFormCollection form,
        string key,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out List<IFormFile>? files)
    {
        var list = CollectFiles(form, key, ref errors, out var keys);
        files = list is null ? null : Keyed(list, keys);
        return files is not null;
    }

    /// <summary>
    /// Reads uploaded files as an <see cref="IFormFileCollection"/> for a generated form-request binder (see
    /// <see cref="TryGetFiles"/>). Each file keeps its raw part name (<c>photos[]</c>, <c>photos[a]</c>), so
    /// <c>GetFile("photos")</c> and <c>GetFiles("photos")</c> find only parts sent as a plain <c>photos</c>; index or
    /// enumerate the collection instead.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFileCollection(
        IFormCollection form,
        string key,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out IFormFileCollection? files)
    {
        var list = CollectFiles(form, key, ref errors, out var keys);
        if (list is null)
        {
            files = null;
            return false;
        }
        var collection = new FormFileCollection();
        collection.AddRange(list);
        files = Keyed(collection, keys);
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="Validation.ValidationFile"/> array for a generated form-request binder (see <see cref="TryGetFiles"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFiles(
        IFormCollection form,
        string key,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out Validation.ValidationFile[]? files)
    {
        var list = CollectFiles(form, key, ref errors, out var keys);
        if (list is null)
        {
            files = null;
            return false;
        }
        var result = new Validation.ValidationFile[list.Count];
        for (var i = 0; i < list.Count; i++)
            result[i] = Validation.ValidationFile.FromFormFile(list[i]);
        files = Keyed(result, keys);
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="List{T}"/> of <see cref="Validation.ValidationFile"/> for a generated form-request binder (see <see cref="TryGetFiles"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFileList(
        IFormCollection form,
        string key,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out List<Validation.ValidationFile>? files)
    {
        var list = CollectFiles(form, key, ref errors, out var keys);
        if (list is null)
        {
            files = null;
            return false;
        }
        var result = new List<Validation.ValidationFile>(list.Count);
        for (var i = 0; i < list.Count; i++)
            result.Add(Validation.ValidationFile.FromFormFile(list[i]));
        files = Keyed(result, keys);
        return true;
    }

    private static T Keyed<T>(T collection, string[]? keys) where T : class
    {
        if (keys is not null)
            FormValidationData.SetFileKeys(collection, keys);
        return collection;
    }

    /// <summary>
    /// The uploaded files whose PHP base name is <paramref name="key"/>, stored as PHP stores <c>$_FILES</c>
    /// (FormValidationData's parser, as an upload: whitespace before an index is dropped), or null when there are
    /// none. PHP silently skips a part whose name is malformed (<c>key[a]x</c>) or whose <c>[]</c> has no integer
    /// key left (<c>key[9223372036854775807]</c> then <c>key[]</c>); here <paramref name="refused"/> is the error
    /// message for the first such part, so it is a 422, never a drop and never a 500.
    /// </summary>
    private static ValidationArray? ParseFiles(IFormCollection form, string key, out string? refused)
    {
        ValidationArray? parsed = null;
        refused = null;
        foreach (var file in form.Files)
        {
            if (file.Name is not { Length: > 0 } name || !string.Equals(FormValidationData.FormBaseName(name), key, StringComparison.Ordinal))
                continue;
            if (!FormValidationData.TryParseFormName(name, out var baseName, out var segments, upload: true))
            {
                refused ??= $"The {name} upload has a malformed name for the {key} field; send {key}[] or {key}[key].";
                continue;
            }
            parsed ??= new ValidationArray();
            if (!FormValidationData.SetParsedFormValue(parsed, baseName, segments, file))
                refused ??= $"The {name} upload cannot be added to the {key} field: no integer key is left after the largest one.";
        }
        return parsed;
    }

    /// <summary>The first uploaded file inside a nested array, to name its part in an error.</summary>
    private static IFormFile? FirstFile(ValidationArray array)
    {
        foreach (var (_, value) in array)
        {
            if (value is IFormFile file)
                return file;
            if (value is ValidationArray nested && FirstFile(nested) is { } inner)
                return inner;
        }
        return null;
    }

    /// <summary>
    /// PHP's <c>$_FILES[key]</c> flattened: the files in array order, and their keys when they are not 0, 1, 2…
    /// A member key written as <c>photos[]</c> names the <c>photos</c> array. A nested element (<c>key[][x]</c>,
    /// <c>key[a][b]</c>) cannot be held by a flat collection: it is a 422 naming the part, and the flat files still bind.
    /// </summary>
    private static List<IFormFile>? CollectFiles(IFormCollection form, string key, ref Dictionary<string, string[]>? errors, out string[]? keys)
    {
        keys = null;
        var baseKey = key.Length > 2 && key.EndsWith("[]", StringComparison.Ordinal) ? key[..^2] : key;
        var parsed = ParseFiles(form, baseKey, out var refused);
        if (refused is not null)
            QueryBinding.AddError(ref errors, baseKey, refused);
        switch (parsed?[baseKey])
        {
            case IFormFile single:
                return [single];
            case ValidationArray array:
            {
                var list = new List<IFormFile>(array.Count);
                var names = new List<string>(array.Count);
                var sequential = true;
                string? tooDeep = null;
                foreach (var (name, value) in array)
                {
                    if (value is not IFormFile file)
                    {
                        tooDeep ??= value is ValidationArray nested ? FirstFile(nested)?.Name : null;
                        continue;
                    }
                    sequential &= name == list.Count.ToString(CultureInfo.InvariantCulture);
                    names.Add(name);
                    list.Add(file);
                }
                if (tooDeep is not null)
                {
                    QueryBinding.AddError(ref errors, baseKey,
                        $"The {tooDeep} upload is nested too deeply for the {baseKey} field; send {baseKey}[] or {baseKey}[key].");
                }
                if (list.Count == 0)
                    return null;
                if (!sequential)
                    keys = [.. names];
                return list;
            }
            default:
                return null;
        }
    }

    /// <summary>The fields to flash as old input: single values, without the token, the method or any password.</summary>
    internal static Dictionary<string, string> OldInput(IFormCollection form, WebOptions options)
    {
        var input = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, values) in form)
        {
            if (options.DontFlash.Contains(key) || key.Contains("password", StringComparison.OrdinalIgnoreCase))
                continue;
            input[key] = values.Count == 1 ? values[0] ?? string.Empty : string.Join(",", (IEnumerable<string?>)values);
        }
        return input;
    }

    /// <summary>A form feature this module configured, so its limits are applied once per request.</summary>
    private sealed class LimitedFormFeature(HttpRequest request, FormOptions options) : FormFeature(request, options);
}
