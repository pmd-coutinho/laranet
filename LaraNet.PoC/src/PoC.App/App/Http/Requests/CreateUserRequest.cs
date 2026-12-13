namespace PoC.App.App.Http.Requests;

public sealed record CreateUserRequest(string Name, string Email, string? Role = null);
