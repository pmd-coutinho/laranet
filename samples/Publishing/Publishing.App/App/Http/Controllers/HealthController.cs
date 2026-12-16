using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace Publishing.App.App.Http.Controllers;

public sealed class HealthController
{
    private static readonly Response OkResponse = Response.Text("OK").Freeze();

    [Get("/health")]
    public Response Check() => OkResponse;
}
