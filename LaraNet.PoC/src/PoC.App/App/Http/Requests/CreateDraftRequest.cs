using LaraNet.Core.Http;
using PoC.Data;

namespace PoC.App.App.Http.Requests;

public sealed record CreateDraftRequest(string Slug, string Title, string Body)
    : CreatePostRequest(Slug, Title, Body), IFormRequest;
