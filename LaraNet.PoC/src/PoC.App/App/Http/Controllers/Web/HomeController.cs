using System.Globalization;
using System.Security.Cryptography;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using PoC.App.App.Http.Views;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>The home page and a streamed, size-limited upload (web routes on both hosts and both storage modes).</summary>
public sealed class HomeController
{
    [Get("/")]
    public Response Index(Request request) => Views_Pages_Home.Render(request);

    [Get("/uploads")]
    public Response CreateUpload(Request request) => Views_Pages_Uploads_Create.Render(request);

    /// <summary>Reads the multipart body within the web limits (413 past them) and reports the file without keeping it.</summary>
    [Post("/uploads")]
    public async Task<Response> StoreUpload(Request request, TimeProvider time)
    {
        var read = await FormBinding.ReadAsync(request).ConfigureAwait(false);
        if (read.Error is { } error)
            return error;

        if (read.Form!.Files.GetFile("attachment") is not { Length: > 0 } file)
        {
            return await Redirect.Back(request)
                .WithErrors(request, new() { ["attachment"] = [ValidationMessages.For(request).Get("required", "attachment")] })
                .WithInputAsync(request).ConfigureAwait(false);
        }

        string sha256;
        await using (var stream = file.OpenReadStream())
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, request.Aborted).ConfigureAwait(false));

        return Views_Pages_Uploads_Show.Render(request, new UploadedFilePage(file.FileName, file.Length, sha256, read.Form["note"].ToString(), time.GetUtcNow()));
    }
}
