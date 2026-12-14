using System.Globalization;
using System.Security.Cryptography;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Views;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>The home page and a streamed, size-limited upload (web routes on both hosts and both storage modes).</summary>
public sealed class HomeController
{
    [Get("/")]
    public Response Index(Request request)
        => Pages.Layout(request, "LaraNet Publishing",
            "<p>A small publishing app on LaraNet. Sign in as any seeded author (for example <code>ada@laranet.dev</code>) " +
            "with the sample password.</p><p><a href=\"/uploads\">Upload a file</a></p>");

    [Get("/uploads")]
    public Response CreateUpload(Request request)
        => Pages.Layout(request, "Upload",
            "<form method=\"post\" action=\"/uploads\" enctype=\"multipart/form-data\">" + Html.CsrfField(request) +
            "<label>File <input type=\"file\" name=\"attachment\"></label>" + Pages.ErrorFor(request, "attachment") +
            Pages.Field(request, "note", "Note", null) + "<button type=\"submit\">Upload</button></form>");

    /// <summary>Reads the multipart body within the web limits (413 past them) and reports the file without keeping it.</summary>
    [Post("/uploads")]
    public async Task<Response> StoreUpload(Request request)
    {
        var read = await FormBinding.ReadAsync(request).ConfigureAwait(false);
        if (read.Error is { } error)
            return error;

        if (read.Form!.Files.GetFile("attachment") is not { Length: > 0 } file)
        {
            return await Redirect.Back(request)
                .WithErrors(request, new() { ["attachment"] = ["Choose a file to upload."] })
                .WithInputAsync(request).ConfigureAwait(false);
        }

        string sha256;
        await using (var stream = file.OpenReadStream())
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, request.Aborted).ConfigureAwait(false));

        return Pages.Layout(request, "Uploaded",
            $"<dl><dt>Name</dt><dd class=\"file-name\">{Html.Encode(file.FileName)}</dd>" +
            $"<dt>Size</dt><dd class=\"file-size\">{file.Length.ToString(CultureInfo.InvariantCulture)}</dd>" +
            $"<dt>SHA-256</dt><dd class=\"file-sha256\">{sha256}</dd>" +
            $"<dt>Note</dt><dd class=\"note\">{Html.Encode(read.Form["note"].ToString())}</dd></dl>");
    }
}
