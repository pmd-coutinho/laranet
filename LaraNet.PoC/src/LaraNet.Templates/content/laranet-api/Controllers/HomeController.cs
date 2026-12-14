using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace LaraNetApi.Controllers;

public sealed class HomeController
{
    private static readonly ApiInfo Info = new("LaraNetApi", "LaraNet");

    [Get("/")]
    public Response Index() => Response.Json(Info, AppJsonContext.Default.ApiInfo);

    [Get("/health")]
    public Response Health() => Response.Text("OK");
}
