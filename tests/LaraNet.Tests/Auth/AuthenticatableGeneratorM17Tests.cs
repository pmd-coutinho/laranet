using System.Collections.Immutable;
using System.Linq.Expressions;
using LaraNet.Core.Auth;
using LaraNet.Generators.Auth;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17's <c>[Authenticatable]</c> generator (Laravel's <c>Authenticatable</c> trait and Sanctum's
/// <c>HasApiTokens</c> by convention) and its diagnostics, LN240 to LN246.
/// </summary>
public sealed class AuthenticatableGeneratorM17Tests
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private sealed record Result(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors, string Generated);

    private static Result Run(string source)
    {
        var compilation = CSharpCompilation.Create(
            "AuthUsers",
            [CSharpSyntaxTree.ParseText(source, Parse, path: "/app/User.cs")],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new AuthenticatableGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var generated = string.Join("\n", output.SyntaxTrees.Where(static t => t.FilePath.EndsWith(".Authenticatable.g.cs", StringComparison.Ordinal)).Select(static t => t.ToString()));
        return new Result(diagnostics, output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray(), generated);
    }

    [Fact]
    public void TheConventionalUser_Compiles_WithLaravelsColumnNames()
    {
        var result = Run("""
            using LaraNet.Core.Auth;
            namespace App.Models;
            [Authenticatable, HasApiTokens]
            public partial class User
            {
                public long Id { get; set; }
                public string Name { get; set; } = "";
                public string EmailAddress { get; set; } = "";
                public string Password { get; set; } = "";
                public string? RememberToken { get; set; }
                public int Age { get; set; }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
        Assert.Contains("\"remember_token\"", result.Generated);
        Assert.Contains("\"email_address\" or \"EmailAddress\" => user => user.EmailAddress == value", result.Generated);
        Assert.Contains("long.TryParse", result.Generated);
        Assert.DoesNotContain("\"age\"", result.Generated); // only string properties are credentials
        Assert.DoesNotContain("\"password\" =>", result.Generated);
    }

    [Fact]
    public void TheGeneratedContract_BehavesAsLaravels_OnTheTestModel()
    {
        IAuthenticatable user = new M17User { Id = 5, Email = "a@b.c", Password = "hash", RememberToken = null };
        Assert.Equal("id", user.GetAuthIdentifierName());
        Assert.Equal("5", user.GetAuthIdentifier());
        Assert.Equal("password", user.GetAuthPasswordName());
        Assert.Equal("hash", user.GetAuthPassword());
        Assert.Equal("remember_token", user.GetRememberTokenName());
        user.SetRememberToken("r");
        Assert.Equal("r", user.GetRememberToken());
        user.SetAuthPassword("new");
        Assert.Equal("new", ((M17User)user).Password);

        Assert.Equal(["name", "email", "api_token"], CredentialKeys<M17User>());
        var users = new[] { new M17User { Id = 1, Email = "x@y.z" }, new M17User { Id = 5, Email = "a@b.c" } }.AsQueryable();
        Assert.Equal(5, users.Single(Where<M17User>("email", "a@b.c")).Id);
        Assert.Equal(5, users.Single(Where<M17User>("Email", "a@b.c")).Id);
        Assert.Equal(5, users.Single(ById<M17User>("5")!).Id);
        Assert.Null(ById<M17User>("5 OR 1=1")); // not an int: no query at all
        Assert.Null(ById<M17User>(""));
        var unknown = Assert.Throws<ArgumentException>(() => Where<M17User>("is_admin", "1"));
        Assert.Contains("name, email, api_token", unknown.Message);

        var tokens = new M17User();
        Assert.False(tokens.TokenCan("posts:read"));
        ((IHasApiTokens)tokens).WithAccessToken(new PersonalAccessToken { Abilities = ["posts:read"] });
        Assert.True(tokens.TokenCan("posts:read"));
        Assert.True(tokens.TokenCant("posts:write"));
        ((IHasApiTokens)tokens).WithAccessToken(TransientToken.Instance);
        Assert.True(tokens.TokenCan("anything"));
    }

    private static IReadOnlyList<string> CredentialKeys<T>() where T : class, IAuthenticatableModel<T> => T.CredentialKeys;

    private static Expression<Func<T, bool>> Where<T>(string key, string? value) where T : class, IAuthenticatableModel<T> => T.WhereCredential(key, value);

    private static Expression<Func<T, bool>>? ById<T>(string id) where T : class, IAuthenticatableModel<T> => T.WhereIdentifier(id);

    [Fact]
    public void NamedProperties_GuidAndStringIdentifiers_AndNoRememberToken_AreSupported()
    {
        var result = Run("""
            using LaraNet.Core.Auth;
            [Authenticatable(Identifier = nameof(Key), Password = nameof(PasswordHash))]
            public partial class Member
            {
                public System.Guid Key { get; set; }
                public string? PasswordHash { get; set; }
                public string UserName { get; set; } = "";
            }
            public static class Outer
            {
                [Authenticatable]
                public partial class Nested { public string Id { get; set; } = ""; public string? Password { get; set; } }
            }
            """);
        Assert.Contains(result.Diagnostics, d => d.Id == "LN240"); // Outer is not partial
        var fixedSource = Run("""
            using LaraNet.Core.Auth;
            [Authenticatable(Identifier = nameof(Key), Password = nameof(PasswordHash))]
            public partial class Member
            {
                public System.Guid Key { get; set; }
                public string? PasswordHash { get; set; }
                public string UserName { get; set; } = "";
            }
            public static partial class Outer
            {
                [Authenticatable]
                public partial class Nested { public string Id { get; set; } = ""; public string? Password { get; set; } }
            }
            """);
        Assert.Empty(fixedSource.Diagnostics);
        Assert.Empty(fixedSource.CompileErrors);
        Assert.Contains("System.Guid.TryParse", fixedSource.Generated);
        Assert.Contains("GetRememberTokenName() => null", fixedSource.Generated);
        Assert.Contains("\"user_name\" or \"UserName\"", fixedSource.Generated);
        Assert.Contains("\"password_hash\"", fixedSource.Generated);
    }

    [Theory]
    [InlineData("LN240", "[Authenticatable] public class U { public int Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN241", "[Authenticatable] public partial class U { public string? Password { get; set; } }")]
    [InlineData("LN241", "[Authenticatable] public partial class U { public decimal Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN241", "[Authenticatable(Identifier = \"Key\")] public partial class U { public int Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN242", "[Authenticatable] public partial class U { public int Id { get; set; } }")]
    [InlineData("LN242", "[Authenticatable] public partial class U { public int Id { get; set; } public byte[]? Password { get; set; } }")]
    [InlineData("LN242", "[Authenticatable] public partial class U { public int Id { get; set; } public string? Password { get; init; } }")]
    [InlineData("LN242", "[Authenticatable] public partial class U { public int Id { get; set; } public string? Password => null; }")]
    [InlineData("LN243", "[Authenticatable(RememberToken = \"Token\")] public partial class U { public int Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN243", "[Authenticatable] public partial class U { public int Id { get; set; } public string? Password { get; set; } public int RememberToken { get; set; } }")]
    [InlineData("LN243", "[Authenticatable] public partial class U { public int Id { get; set; } public string? Password { get; set; } public string? RememberToken { get; init; } }")]
    [InlineData("LN244", "[HasApiTokens] public partial class U { public int Id { get; set; } }")]
    [InlineData("LN245", "[Authenticatable] public partial class U<T> { public int Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN245", "[Authenticatable] public abstract partial class U { public int Id { get; set; } public string? Password { get; set; } }")]
    [InlineData("LN246", "[Authenticatable] public partial class U : IAuthenticatable { public int Id { get; set; } public string? Password { get; set; } }")]
    public void Diagnostics(string id, string declaration)
    {
        var result = Run("using LaraNet.Core.Auth;\n" + declaration);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("/app/User.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.DoesNotContain("partial class", result.Generated);
    }

    [Fact]
    public void Generator_IsIncremental_AnUnrelatedEditReusesTheOutput()
    {
        const string user = "using LaraNet.Core.Auth;\n[Authenticatable] public partial class U { public int Id { get; set; } public string? Password { get; set; } }\n";
        var compilation = CSharpCompilation.Create("Inc", [CSharpSyntaxTree.ParseText(user, Parse)],
            AppDomain.CurrentDomain.GetAssemblies().Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new AuthenticatableGenerator().AsSourceGenerator()], parseOptions: Parse,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);
        driver = driver.RunGenerators(compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("public class Other { }", Parse)));
        var outputs = driver.GetRunResult().Results.Single().TrackedOutputSteps.SelectMany(static s => s.Value).SelectMany(static s => s.Outputs);
        Assert.All(outputs, o => Assert.Contains(o.Reason, new[] { IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged }));
    }
}
