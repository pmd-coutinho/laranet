using System.Linq.Expressions;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>Authenticatable</c> contract: what a guard needs from a user. Mark a <c>partial</c> class
/// <see cref="AuthenticatableAttribute"/> and the source generator implements it from the conventional properties
/// <c>Id</c>, <c>Password</c> and <c>RememberToken</c> (as Laravel's <c>Authenticatable</c> trait reads the
/// <c>id</c>, <c>password</c> and <c>remember_token</c> columns). A user type you cannot change can stay as it is:
/// its <see cref="UserProvider{TUser}"/> answers these questions instead.
/// </summary>
public interface IAuthenticatable
{
    /// <summary><c>getAuthIdentifierName</c>: the identifier's column, <c>"id"</c> by convention.</summary>
    string GetAuthIdentifierName();

    /// <summary><c>getAuthIdentifier</c>, as the invariant string the session stores.</summary>
    string GetAuthIdentifier();

    /// <summary><c>getAuthPasswordName</c>: <c>"password"</c> by convention.</summary>
    string GetAuthPasswordName();

    /// <summary><c>getAuthPassword</c>: the password hash, or null for a user without a password.</summary>
    string? GetAuthPassword();

    /// <summary>Stores a new password hash (Laravel's <c>forceFill([passwordName =&gt; $hash])</c>); the provider saves it.</summary>
    void SetAuthPassword(string hash);

    /// <summary><c>getRememberToken</c>, or null when the user has none (or the type has no remember token).</summary>
    string? GetRememberToken();

    /// <summary><c>setRememberToken</c>. Ignored by a type without a remember token.</summary>
    void SetRememberToken(string? value);

    /// <summary><c>getRememberTokenName</c>: <c>"remember_token"</c>, or null when the type has no remember token.</summary>
    string? GetRememberTokenName();
}

/// <summary>
/// The static half of a generated <see cref="IAuthenticatable"/>: the EF Core user provider builds its queries from
/// these, without reflection. Implemented by the source generator for <see cref="AuthenticatableAttribute"/> classes.
/// </summary>
public interface IAuthenticatableModel<TSelf> : IAuthenticatable where TSelf : class, IAuthenticatableModel<TSelf>
{
    /// <summary><c>where id = ?</c> for a session or cookie identifier; null when the text is not a valid identifier.</summary>
    static abstract Expression<Func<TSelf, bool>>? WhereIdentifier(string identifier);

    /// <summary>
    /// <c>where &lt;column&gt; = ?</c> for one credential (Laravel's <c>retrieveByCredentials</c>). The key is the
    /// column name (<c>email</c>, <c>user_name</c>) or the property name (<c>Email</c>). Throws for a key that names
    /// no string property, as Laravel's query would fail on an unknown column.
    /// </summary>
    static abstract Expression<Func<TSelf, bool>> WhereCredential(string key, string? value);

    /// <summary>The credential keys <see cref="WhereCredential"/> accepts, for error messages and the route listing.</summary>
    static abstract IReadOnlyList<string> CredentialKeys { get; }
}

/// <summary>
/// Marks a <c>partial</c> user class for the source generator, which implements <see cref="IAuthenticatable"/> and
/// <see cref="IAuthenticatableModel{TSelf}"/> on it (Laravel's <c>Authenticatable</c> trait). By convention the
/// identifier is <c>Id</c> (int, long, short, Guid or string), the password hash <c>Password</c> (string) and the
/// remember token <c>RememberToken</c> (string, optional: without it remember-me is off for the type). Name other
/// properties with the attribute's properties. Errors are reported at build time (LN240 to LN247).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AuthenticatableAttribute : Attribute
{
    /// <summary>The identifier property. Default <c>Id</c>.</summary>
    public string? Identifier { get; set; }

    /// <summary>The password hash property. Default <c>Password</c>.</summary>
    public string? Password { get; set; }

    /// <summary>The remember token property. Default <c>RememberToken</c> when the class has one.</summary>
    public string? RememberToken { get; set; }
}

/// <summary>
/// Laravel Sanctum's <c>HasApiTokens</c> trait. On an <see cref="AuthenticatableAttribute"/> class the generator adds
/// <c>CurrentAccessToken</c>, <c>TokenCan</c>, <c>TokenCant</c> and <c>WithAccessToken</c>, and implements
/// <see cref="IHasApiTokens"/>. The token is also on the request (<c>request.CurrentAccessToken()</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class HasApiTokensAttribute : Attribute;

/// <summary>A user that can carry the access token it authenticated with (Sanctum's <c>HasApiTokens</c>).</summary>
public interface IHasApiTokens
{
    /// <summary><c>currentAccessToken()</c>: the token of this request, or null.</summary>
    IAccessToken? CurrentAccessToken { get; }

    /// <summary><c>withAccessToken($token)</c>.</summary>
    void WithAccessToken(IAccessToken? token);
}

/// <summary>Sanctum's <c>HasAbilities</c>: a token's abilities.</summary>
public interface IAccessToken
{
    /// <summary><c>can($ability)</c>: true when the token has the ability or <c>*</c>.</summary>
    bool Can(string ability);

    /// <summary><c>cant($ability)</c>.</summary>
    bool Cant(string ability) => !Can(ability);
}

/// <summary>
/// Sanctum's <c>TransientToken</c>: the token a user gets when Sanctum authenticated them through the session (an SPA),
/// which can do anything.
/// </summary>
public sealed class TransientToken : IAccessToken
{
    /// <summary>The shared instance.</summary>
    public static readonly TransientToken Instance = new();

    public bool Can(string ability) => true;
}
