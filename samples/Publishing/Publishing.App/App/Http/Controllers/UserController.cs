using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Models;
using Publishing.App.App.Services;

namespace Publishing.App.App.Http.Controllers;

public sealed class UserController
{
    [Get("/api/v1/users/{id:int}")]
    public Response Show(int id, IUserService users)
    {
        var user = users.GetById(id);
        return Response.Json(user, AppJsonContext.Default.UserDto);
    }

    [Post("/api/v1/users")]
    public Response Store([FromBody] CreateUserRequest payload, IUserService users)
    {
        var created = users.Create(payload);
        return Response.Json(created, AppJsonContext.Default.UserDto, statusCode: 201);
    }
}
