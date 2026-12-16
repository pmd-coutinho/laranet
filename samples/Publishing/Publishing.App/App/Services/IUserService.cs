using Publishing.App.App.Http.Requests;
using Publishing.App.App.Models;

namespace Publishing.App.App.Services;

public interface IUserService
{
    UserDto GetById(int id);
    UserDto Create(CreateUserRequest request);
}

public sealed class InMemoryUserService : IUserService
{
    private static int _nextId = 1000;

    public UserDto GetById(int id)
        => new(id, $"User {id}", $"user{id}@laranet.dev", "member");

    public UserDto Create(CreateUserRequest request)
    {
        var id = Interlocked.Increment(ref _nextId);
        return new UserDto(id, request.Name, request.Email, request.Role ?? "member");
    }
}
