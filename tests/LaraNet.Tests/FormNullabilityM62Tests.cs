using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

// ---- M6.2: a non-nullable reference-type member of an IFormRequest body is never null in the action.

// Validate() forgets Title. Without the framework check, {} would reach the action with Title == null.
public sealed record M62ForgetfulForm(string Title, string? Note, int Count) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => null;
}

// Validate() checks Summary only, with its own message; Title is left to the framework.
public sealed record M62SummaryForm(string Title, string Summary) : IFormRequest
{
    public const string SummaryMessage = "Write a summary first.";

    public Dictionary<string, string[]>? Validate()
        => string.IsNullOrWhiteSpace(Summary) ? new() { ["summary"] = [SummaryMessage] } : null;
}

// Validate() reports Title itself (its message must win) and ignores Priority, which the framework adds.
public sealed record M62OwnTitleForm(string Title, string Priority) : IFormRequest
{
    public const string TitleMessage = "Give the issue a title.";

    public Dictionary<string, string[]>? Validate()
        => Title is null ? new() { ["title"] = [TitleMessage] } : null;
}

// Read through a source-generated context with a snake_case policy; Reference is renamed by attribute.
public sealed record M62SnakeForm(string DisplayName, [property: JsonPropertyName("ref")] string Reference, string? Comment) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => null;
}

// Not a form request: no validation, so a missing member still arrives as null (documented).
public sealed record M62PlainBody(string Title);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(M62SnakeForm))]
public sealed partial class M62SnakeJsonContext : JsonSerializerContext;

public sealed class M62Calls
{
    public int Count;
}

public sealed class M62FormsController(M62Calls calls)
{
    [Post("/m62/forgetful")]
    public Response Forgetful([FromBody] M62ForgetfulForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"title={form.Title.Length}:{form.Title} note={form.Note ?? "-"} count={form.Count}");
    }

    [Post("/m62/summary")]
    public Response Summary([FromBody] M62SummaryForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"{form.Title}: {form.Summary}");
    }

    [Post("/m62/own-title")]
    public Response OwnTitle([FromBody] M62OwnTitleForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"{form.Title}/{form.Priority}");
    }

    [Post("/m62/snake")]
    public Response Snake([FromBody] M62SnakeForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"{form.DisplayName} {form.Reference}");
    }

    [Post("/m62/plain")]
    public Response Plain([FromBody] M62PlainBody body)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text(body.Title is null ? "null title" : body.Title);
    }
}

// ---- Review fixes: members System.Text.Json sets in other ways than a public setter (finding 1), and a
// ---- `new` declaration that relaxes a base member (finding 5). None of their Validate() methods check Name.

public sealed class M62IncludePrivateSetterForm : IFormRequest
{
    [JsonInclude] public string Name { get; private set; } = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62PrivateConstructorForm : IFormRequest
{
    [JsonConstructor]
    private M62PrivateConstructorForm(string name) => Name = name;
    public string Name { get; }
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62IncludeFieldForm : IFormRequest
{
    [JsonInclude] public string Name = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

// JSON does not read fields without [JsonInclude] (IncludeFields is off), so this one is not checked (N3).
public sealed class M62PublicFieldForm : IFormRequest
{
    public string Name = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

public abstract class M62LooseBaseForm : IFormRequest
{
    public abstract string? Name { get; set; }
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62TightenedOverrideForm : M62LooseBaseForm
{
    // Tightening the setter is the case under test.
#pragma warning disable CS8765
    public override string Name { get; set; } = null!;
#pragma warning restore CS8765
}

public class M62StrictBaseForm : IFormRequest
{
    public string Name { get; set; } = "";
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62RelaxedHidingForm : M62StrictBaseForm
{
    public new string? Name { get; set; }
}

// Two public constructors: JSON uses the parameterless one, so Name is never set and not checked (N4).
public sealed class M62TwoConstructorForm : IFormRequest
{
    public M62TwoConstructorForm() { }
    public M62TwoConstructorForm(string name) => Name = name;
    public string Name { get; } = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

// A private `new` member is invisible to JSON, which binds the public base property: still required (N5).
public class M62PublicBaseForm : IFormRequest
{
    public string Name { get; set; } = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62PrivateHidingForm : M62PublicBaseForm
{
    private new string? Name { get; set; }
}

public class M62IgnoredBaseForm : IFormRequest
{
    [JsonIgnore] public virtual string Name { get; set; } = null!;
    public Dictionary<string, string[]>? Validate() => null;
}

public sealed class M62VisibleOverrideForm : M62IgnoredBaseForm
{
    public override string Name { get; set; } = null!;
}

public sealed class M62HiddenByFieldForm : M62PublicBaseForm
{
    public new string? Name;
}

public sealed class M62ReviewFormsController(M62Calls calls)
{
    private Response Name(string? name)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text(name ?? "NULL");
    }

    [Post("/m62/review/private-setter")]
    public Response PrivateSetter([FromBody] M62IncludePrivateSetterForm form) => Name(form.Name);

    [Post("/m62/review/private-ctor")]
    public Response PrivateCtor([FromBody] M62PrivateConstructorForm form) => Name(form.Name);

    [Post("/m62/review/include-field")]
    public Response IncludeField([FromBody] M62IncludeFieldForm form) => Name(form.Name);

    [Post("/m62/review/two-ctor")]
    public Response TwoCtor([FromBody] M62TwoConstructorForm form) => Name(form.Name);

    [Post("/m62/review/private-hide")]
    public Response PrivateHide([FromBody] M62PrivateHidingForm form) => Name(((M62PublicBaseForm)form).Name);

    [Post("/m62/review/public-field")]
    public Response PublicField([FromBody] M62PublicFieldForm form) => Name(form.Name);

    [Post("/m62/review/visible")]
    public Response Visible([FromBody] M62VisibleOverrideForm form) => Name(form.Name);

    [Post("/m62/review/field-hide")]
    public Response FieldHide([FromBody] M62HiddenByFieldForm form) => Name(((M62PublicBaseForm)form).Name);

    [Post("/m62/review/override")]
    public Response Override([FromBody] M62TightenedOverrideForm form) => Name(form.Name);

    [Post("/m62/review/hiding")]
    public Response Hiding([FromBody] M62RelaxedHidingForm form) => Name(form.Name);
}

public sealed class FormNullabilityM62Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M62Calls>();
        })
        // M25: these tests pin the binder itself; TrimStrings and ConvertEmptyStringsToNull (on by default) are tested in M25's.
        .WithMiddleware(m => m.Remove<LaraNet.Core.Http.Middleware.TrimStrings>().Remove<LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull>())
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/m62/forgetful", GeneratedDispatchers.M62FormsController_Forgetful);
            router.Post("/m62/summary", GeneratedDispatchers.M62FormsController_Summary);
            router.Post("/m62/snake", GeneratedDispatchers.M62FormsController_Snake);
            router.Post("/m62/own-title", GeneratedDispatchers.M62FormsController_OwnTitle);
            router.Post("/m62/plain", GeneratedDispatchers.M62FormsController_Plain);
            router.Post("/m62/review/private-setter", GeneratedDispatchers.M62ReviewFormsController_PrivateSetter);
            router.Post("/m62/review/private-ctor", GeneratedDispatchers.M62ReviewFormsController_PrivateCtor);
            router.Post("/m62/review/include-field", GeneratedDispatchers.M62ReviewFormsController_IncludeField);
            router.Post("/m62/review/public-field", GeneratedDispatchers.M62ReviewFormsController_PublicField);
            router.Post("/m62/review/two-ctor", GeneratedDispatchers.M62ReviewFormsController_TwoCtor);
            router.Post("/m62/review/private-hide", GeneratedDispatchers.M62ReviewFormsController_PrivateHide);
            router.Post("/m62/review/visible", GeneratedDispatchers.M62ReviewFormsController_Visible);
            router.Post("/m62/review/field-hide", GeneratedDispatchers.M62ReviewFormsController_FieldHide);
            router.Post("/m62/review/override", GeneratedDispatchers.M62ReviewFormsController_Override);
            router.Post("/m62/review/hiding", GeneratedDispatchers.M62ReviewFormsController_Hiding);
        }))
        .Build();

    private static async Task<(int Status, string Body)> Post(Application app, string path, string body)
    {
        var response = await app.Kernel.HandleAsync(Request.Create("POST", path, body), CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task MissingOrNullRequiredMemberIsA422AndTheActionIsNotCalled()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();
        const string required = """{"errors":{"title":["The title field is required."]}}""";

        // The reflection fallback reads with web defaults, so the key is camelCase.
        Assert.Equal((422, required), await Post(app, "/m62/forgetful", "{}"));
        Assert.Equal((422, required), await Post(app, "/m62/forgetful", """{"title":null,"note":"n","count":3}"""));
        Assert.Equal(0, calls.Count);

        // Nullable and value-type members are not required; an empty string is not null.
        Assert.Equal((200, "title=0: note=- count=0"), await Post(app, "/m62/forgetful", """{"title":""}"""));
        Assert.Equal((200, "title=1:t note=n count=2"), await Post(app, "/m62/forgetful", """{"title":"t","note":"n","count":2}"""));
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task ValidateRunsFirstAndItsMessagesWin()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();

        // Both members are missing: one response with Validate()'s error first, then the member it did not report.
        Assert.Equal((422, """{"errors":{"summary":["Write a summary first."],"title":["The title field is required."]}}"""),
            await Post(app, "/m62/summary", "{}"));
        // Validate() passes, so the framework reports the member it ignored.
        Assert.Equal((422, """{"errors":{"title":["The title field is required."]}}"""), await Post(app, "/m62/summary", """{"summary":"s"}"""));
        Assert.Equal((200, "t: s"), await Post(app, "/m62/summary", """{"title":"t","summary":"s"}"""));
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public async Task ValidatesMessageWinsForAKeyItReportsAndTheRestComeInTheSameResponse()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();

        // Title: Validate()'s own message, not the framework's. Priority: the framework's, in the same response.
        Assert.Equal((422, """{"errors":{"title":["Give the issue a title."],"priority":["The priority field is required."]}}"""),
            await Post(app, "/m62/own-title", "{}"));
        Assert.Equal((422, """{"errors":{"priority":["The priority field is required."]}}"""),
            await Post(app, "/m62/own-title", """{"title":"t"}"""));
        Assert.Equal((200, "t/p"), await Post(app, "/m62/own-title", """{"title":"t","priority":"p"}"""));
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public void RequiredErrorsAreAddedAfterValidatesWithoutReplacingThem()
    {
        var members = new FormRequiredMembers(null, ["Title", "Priority"], [null, null]);
        var fromValidate = new Dictionary<string, string[]> { ["status"] = ["Bad status."], ["title"] = ["Mine."] };

        var errors = members.CreateErrors(fromValidate);
        members.Add(errors, 0);
        members.Add(errors, 1);

        Assert.Equal(["status", "title", "priority"], errors.Keys);
        Assert.Equal(["Mine."], errors["title"]);
        Assert.Equal(["The priority field is required."], errors["priority"]);
        // Validate()'s dictionary is copied, not changed: an application may return a cached one.
        Assert.Equal(2, fromValidate.Count);
    }

    [Fact]
    public async Task KeysAreTheJsonNamesFromTheNamingPolicyAndJsonPropertyName()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();

        // One entry per null member, in declaration order; the nullable Comment is not required.
        Assert.Equal(
            (422, """{"errors":{"display_name":["The display_name field is required."],"ref":["The ref field is required."]}}"""),
            await Post(app, "/m62/snake", "{}"));
        Assert.Equal(
            (422, """{"errors":{"ref":["The ref field is required."]}}"""),
            await Post(app, "/m62/snake", """{"display_name":"Ada"}"""));
        Assert.Equal((200, "Ada R-1"), await Post(app, "/m62/snake", """{"display_name":"Ada","ref":"R-1"}"""));
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public async Task BodyThatIsNotAFormRequestIsNotChecked()
    {
        await using var app = BuildApp();
        Assert.Equal((200, "null title"), await Post(app, "/m62/plain", "{}"));
    }

    [Fact]
    public void JsonNamesAreResolvedOnceFromTheOptions()
    {
        var resolutions = 0;
        var members = new FormRequiredMembers(
            () =>
            {
                Interlocked.Increment(ref resolutions);
                return M62SnakeJsonContext.Default.M62SnakeForm.Options;
            },
            ["DisplayName", "Reference"],
            [null, "ref"]);

        var first = members.CreateErrors();
        members.Add(first, 0);
        members.Add(first, 1);
        var second = members.CreateErrors();
        members.Add(second, 1);

        Assert.Equal(["display_name", "ref"], first.Keys);
        Assert.Equal(["The display_name field is required."], first["display_name"]);
        Assert.Same(first["ref"], second["ref"]);
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public void GeneratorChecksOnlyNonNullableReferenceMembersJsonCanSet()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public class FormBase
            {
                public string Tenant { get; set; } = null!;
            }

            public sealed class MixedForm : FormBase, IFormRequest
            {
                public string Title { get; set; } = null!;
                public string? Note { get; set; }
                public int Count { get; set; }
                public int? Rank { get; set; }
                public List<string> Tags { get; init; } = null!;
                [JsonPropertyName("ext_ref")] public string ExternalRef { get; set; } = null!;
                public string Display => Title + Note;
                public string Fixed { get; } = "fixed";
                [JsonIgnore] public string Ignored { get; set; } = null!;
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string WrittenWhenSet { get; set; } = null!;
                public string @event { get; set; } = null!;
            #nullable disable
                public string Oblivious { get; set; }
            #nullable restore
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed record PositionalForm(string Name, string? Alias, long Id) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed record PlainBody(string Name);

            public sealed class FormsController
            {
                [Post("/mixed")]
                public Response Mixed([FromBody] MixedForm form) => Response.Text("ok");

                [Post("/positional")]
                public Response Positional([FromBody] PositionalForm form) => Response.Text("ok");

                [Post("/plain")]
                public Response Plain([FromBody] PlainBody body) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);

        // Base type first, then declaration order. Skipped: nullable, value types, computed and get-only members,
        // [JsonIgnore] (Always), and the oblivious member.
        Assert.Contains("""
                    internal static readonly global::LaraNet.Core.Http.FormRequiredMembers F0_FormsController_Mixed_form = new(
                        null,
                        new string[] { "Tenant", "Title", "Tags", "ExternalRef", "WrittenWhenSet", "event" },
                        new string?[] { null, null, null, "ext_ref", null, null });
            """.ReplaceLineEndings(), source.ReplaceLineEndings());
        Assert.Contains("""
                    if (global::LaraNet.Core.Localization.LocalizedValidation.Validate(p0, request, out var p0Errors) is { } p0Error) return p0Error;
                    if (p0.Tenant is null || p0.Title is null || p0.Tags is null || p0.ExternalRef is null || p0.WrittenWhenSet is null || p0.@event is null)
                    {
                        var p0Missing = FormRequiredMembers.F0_FormsController_Mixed_form.CreateErrors(p0Errors);
                        if (p0.Tenant is null) global::LaraNet.Core.Localization.LocalizedValidation.AddRequired(FormRequiredMembers.F0_FormsController_Mixed_form, p0Missing, 0, request);
            """.ReplaceLineEndings(), source.ReplaceLineEndings());
        Assert.Contains("if (p0.@event is null) global::LaraNet.Core.Localization.LocalizedValidation.AddRequired(FormRequiredMembers.F0_FormsController_Mixed_form, p0Missing, 5, request);", source);
        Assert.Contains("return global::LaraNet.Core.Http.Response.ValidationFailed(p0Missing);", source);
        // Validate()'s own errors are sent as they are, without a copy, when no required entry is added.
        Assert.Contains("if (p0Errors is not null) return global::LaraNet.Core.Http.Response.ValidationFailed(p0Errors);", source);

        // Record positional properties are covered; the nullable and value-type parameters are not.
        Assert.Contains("new string[] { \"Name\" },", source);
        Assert.Contains("if (p0.Name is null)", source);

        // A body that is not a form request gets no check.
        Assert.DoesNotContain("FormsController_Plain_body", source);
    }

    [Theory]
    [InlineData("private-setter")]
    [InlineData("private-ctor")]
    [InlineData("include-field")]
    [InlineData("private-hide")]
    [InlineData("visible")]
    [InlineData("field-hide")]
    [InlineData("override")]
    public async Task MembersJsonSetsWithoutAPublicSetterAreRequiredToo(string route)
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();
        const string required = """{"errors":{"name":["The name field is required."]}}""";

        Assert.Equal((422, required), await Post(app, $"/m62/review/{route}", "{}"));
        Assert.Equal((422, required), await Post(app, $"/m62/review/{route}", """{"name":null}"""));
        Assert.Equal(0, calls.Count);

        Assert.Equal((200, "Ada"), await Post(app, $"/m62/review/{route}", """{"name":"Ada"}"""));
    }

    [Fact]
    public async Task NewDeclarationThatRelaxesABaseMemberIsOptional()
    {
        await using var app = BuildApp();
        Assert.Equal((200, "NULL"), await Post(app, "/m62/review/hiding", "{}"));
        Assert.Equal((200, "NULL"), await Post(app, "/m62/review/hiding", """{"name":null}"""));
        Assert.Equal((200, "Ada"), await Post(app, "/m62/review/hiding", """{"name":"Ada"}"""));
    }

    [Fact]
    public void GeneratorCollectsMembersTheWayJsonSetsThem()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public abstract class LooseBase : IFormRequest
            {
                public abstract string? Tightened { get; set; }
                public string Relaxed { get; set; } = "";
                [JsonPropertyName("inherited_name")] public virtual string? Renamed { get; set; }
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed class EveryWayForm : LooseBase
            {
                [JsonConstructor]
                private EveryWayForm(string byConstructor, string readonlyField)
                {
                    ByConstructor = byConstructor;
                    ReadonlyField = readonlyField;
                }

                public override string Tightened { get; set; } = null!;
                public new string? Relaxed { get; set; }
                public override string Renamed { get; set; } = null!;
                [JsonInclude] public string PrivateSetter { get; private set; } = null!;
                public string ByConstructor { get; }
                [JsonInclude] public string IncludedField = null!;
                public string PublicField = null!;
                [JsonInclude] public readonly string ReadonlyField;
                [JsonInclude] public readonly string IncludedUnboundReadonly = "x";
                public readonly string UnsetReadonlyField = "x";
                public string? NullableField;
                public int ValueField;
                [JsonInclude] private string PrivateIncluded { get; set; } = null!;
                [JsonIgnore] public string IgnoredField = null!;
                public const string Constant = "c";
                public static string Shared = "";
            }

            public sealed class FormsController
            {
                [Post("/every-way")]
                public Response EveryWay([FromBody] EveryWayForm form) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        // Base declarations first; JSON uses the override’s own attributes.
        Assert.Contains("""
            new string[] { "Tightened", "Renamed", "PrivateSetter", "ByConstructor", "IncludedField", "ReadonlyField" },
            """.Trim(), source);
        Assert.Contains("""new string?[] { null, null, null, null, null, null });""", source);
    }

    [Fact]
    public async Task MembersJsonNeverSetsAreNotRequired()
    {
        await using var app = BuildApp();
        // A plain public field (N3) and a getter-only property that only a second constructor sets (N4): JSON never
        // sets them, so the key in the body is not a reason to answer 422 "required".
        Assert.Equal((200, "NULL"), await Post(app, "/m62/review/public-field", """{"name":"Ada"}"""));
        Assert.Equal((200, "NULL"), await Post(app, "/m62/review/two-ctor", """{"name":"Ada"}"""));
    }

    [Fact]
    public void GeneratorPicksTheConstructorJsonUses()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public abstract class FormBase : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }
            // Parameterless and parameterized: JSON uses the parameterless one, so A is not bound.
            public sealed class WithDefault : FormBase
            {
                public WithDefault() { }
                public WithDefault(string a) => A = a;
                public string A { get; } = "";
            }
            // The only public constructor binds B.
            public sealed class Single : FormBase
            {
                public Single(string b) => B = b;
                public string B { get; }
            }
            // Two parameterized public constructors and no [JsonConstructor]: JSON uses none.
            public sealed class Ambiguous : FormBase
            {
                public Ambiguous(string c) => C = c;
                public Ambiguous(string c, int d) => C = c;
                public string C { get; }
            }
            // [JsonConstructor] wins over the public parameterless one.
            public sealed class Marked : FormBase
            {
                public Marked() { }
                [JsonConstructor] internal Marked(string e) => E = e;
                public string E { get; } = "";
            }

            public sealed class FormsController
            {
                [Post("/1")] public Response One([FromBody] WithDefault form) => Response.Text("ok");
                [Post("/2")] public Response Two([FromBody] Single form) => Response.Text("ok");
                [Post("/3")] public Response Three([FromBody] Ambiguous form) => Response.Text("ok");
                [Post("/4")] public Response Four([FromBody] Marked form) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.DoesNotContain("FormsController_One_form", source);
        Assert.Contains("F0_FormsController_Two_form = new(", source);
        Assert.Contains("new string[] { \"B\" },", source);
        Assert.DoesNotContain("FormsController_Three_form", source);
        Assert.Contains("F1_FormsController_Four_form = new(", source);
        Assert.Contains("new string[] { \"E\" },", source);
    }

    [Fact]
    public void FieldNamesCannotCollideWithADispatcher()
    {
        // The old field name, {Controller}_{Method}_{param}_RequiredMembers, was the dispatcher name of the second action.
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public sealed record NoteForm(string Title) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed class C
            {
                [Post("/a")]
                public Response Store([FromBody] NoteForm form) => Response.Text("ok");

                [Post("/b")]
                public Response Store_form_RequiredMembers([FromBody] NoteForm form) => Response.Text("ok");

                [Post("/c")]
                public Response Store_form([FromBody] NoteForm form) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("FormRequiredMembers.F0_C_Store_form.CreateErrors(p0Errors)", source);
        Assert.Contains("FormRequiredMembers.F1_C_Store_form_RequiredMembers_form.CreateErrors(p0Errors)", source);
    }

    [Fact]
    public void GeneratorReadsTheNamingPolicyFromTheBodysJsonTypeInfo()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public sealed record NamedForm(string Title) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }

            [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.KebabCaseLower)]
            [JsonSerializable(typeof(NamedForm))]
            public sealed partial class NamedJsonContext : JsonSerializerContext;

            public sealed class FormsController
            {
                [Post("/named")]
                public Response Named([FromBody] NamedForm form) => Response.Text("ok");
            }
            """, compile: false);

        Assert.Empty(diagnostics);
        Assert.Contains("static () => global::NamedJsonContext.Default.NamedForm.Options,", source);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code, bool compile = true)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M62Forms",
            [CSharpSyntaxTree.ParseText(code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code must compile. A test with a JsonSerializerContext passes compile: false, because the
        // JSON source generator does not run here and the context's Default property is missing.
        if (compile && !diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        }

        return (diagnostics, source);
    }
}
