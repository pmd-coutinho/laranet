using LaraNet.Core.Http;
using PoC.Data;

namespace PoC.App.App.Http.Requests;

public sealed record UpdateDraftRequest(string Title, string Body)
    : UpdatePostRequest(Title, Body), IFormRequest;
