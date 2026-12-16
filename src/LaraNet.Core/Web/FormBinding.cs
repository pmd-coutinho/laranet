using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using LaraNet.Core.Http;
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
                return new(await ReadRawAsync(raw, options, request.Aborted).ConfigureAwait(false), null);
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
        var form = await ReadTestFormAsync(request).ConfigureAwait(false);
        if (request.WebState is { } state)
            state.TestForm = form;
        return new(form, null);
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
    /// Reads one uploaded file for a generated form-request binder. Missing returns false (leaving the member null);
    /// multiple files under the same field name produce a 422 error.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFile(
        IFormCollection form,
        string key,
        string repeatedMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out IFormFile? file)
    {
        var files = form.Files.GetFiles(key);
        if (files.Count == 0)
        {
            file = null;
            return false;
        }
        if (files.Count > 1)
        {
            QueryBinding.AddError(ref errors, key, repeatedMessage);
            file = null;
            return false;
        }
        file = files[0];
        return true;
    }

    /// <summary>
    /// Reads one uploaded file as a <see cref="Validation.ValidationFile"/> for a generated form-request binder.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFile(
        IFormCollection form,
        string key,
        string repeatedMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out Validation.ValidationFile? file)
    {
        if (!TryGetFile(form, key, repeatedMessage, ref errors, out var formFile))
        {
            file = null;
            return false;
        }
        file = Validation.ValidationFile.FromFormFile(formFile);
        return true;
    }

    /// <summary>
    /// Reads zero or more uploaded files for a generated form-request binder, matching <paramref name="key"/> and
    /// <c>{key}[]</c> (HTML / Laravel array syntax) in upload order. Missing returns false (leaving the member null).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFiles(
        IFormCollection form,
        string key,
        [NotNullWhen(true)] out IFormFile[]? files)
    {
        var list = CollectFiles(form, key);
        if (list is null)
        {
            files = null;
            return false;
        }
        files = list.ToArray();
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="List{T}"/> for a generated form-request binder.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFileList(
        IFormCollection form,
        string key,
        [NotNullWhen(true)] out List<IFormFile>? files)
    {
        files = CollectFiles(form, key);
        return files is not null;
    }

    /// <summary>Reads uploaded files as an <see cref="IFormFileCollection"/> for a generated form-request binder.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetFileCollection(
        IFormCollection form,
        string key,
        [NotNullWhen(true)] out IFormFileCollection? files)
    {
        var list = CollectFiles(form, key);
        if (list is null)
        {
            files = null;
            return false;
        }
        var collection = new FormFileCollection();
        collection.AddRange(list);
        files = collection;
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="Validation.ValidationFile"/> array for a generated form-request binder.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFiles(
        IFormCollection form,
        string key,
        [NotNullWhen(true)] out Validation.ValidationFile[]? files)
    {
        var list = CollectFiles(form, key);
        if (list is null)
        {
            files = null;
            return false;
        }
        var result = new Validation.ValidationFile[list.Count];
        for (var i = 0; i < list.Count; i++)
            result[i] = Validation.ValidationFile.FromFormFile(list[i]);
        files = result;
        return true;
    }

    /// <summary>Reads uploaded files as a <see cref="List{T}"/> of <see cref="Validation.ValidationFile"/> for a generated form-request binder.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool TryGetValidationFileList(
        IFormCollection form,
        string key,
        [NotNullWhen(true)] out List<Validation.ValidationFile>? files)
    {
        var list = CollectFiles(form, key);
        if (list is null)
        {
            files = null;
            return false;
        }
        var result = new List<Validation.ValidationFile>(list.Count);
        for (var i = 0; i < list.Count; i++)
            result.Add(Validation.ValidationFile.FromFormFile(list[i]));
        files = result;
        return true;
    }

    private static List<IFormFile>? CollectFiles(IFormCollection form, string key)
    {
        List<IFormFile>? matched = null;
        var allowBrackets = !key.EndsWith("[]", StringComparison.Ordinal);
        foreach (var file in form.Files)
        {
            if (MatchesFileArrayKey(file.Name, key, allowBrackets))
            {
                matched ??= new List<IFormFile>();
                matched.Add(file);
            }
        }
        return matched;
    }

    private static bool MatchesFileArrayKey(string? name, string key, bool allowBrackets)
    {
        if (name is null)
            return false;
        if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            return true;
        return allowBrackets &&
               name.Length == key.Length + 2 &&
               name.EndsWith("[]", StringComparison.Ordinal) &&
               name.AsSpan(0, key.Length).Equals(key.AsSpan(), StringComparison.OrdinalIgnoreCase);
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
