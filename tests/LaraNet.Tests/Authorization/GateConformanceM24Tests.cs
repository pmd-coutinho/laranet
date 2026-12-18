using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Authorization;

public sealed record M24GateUser(int Id, bool Admin = false);

public sealed record M24GatePost(int UserId);

/// <summary>The recording's <c>GatePostPolicy</c>.</summary>
public sealed class M24GatePostPolicy : IResourcePolicy<M24GateUser, M24GatePost>, IPolicyBefore<M24GateUser>
{
    public PolicyResult? Before(M24GateUser user, string ability) => user.Id == 99 ? true : null;

    public PolicyResult Authorize(M24GateUser user, M24GatePost post, string ability) => ability switch
    {
        "update" => user.Id == post.UserId,
        "delete" => user.Id == post.UserId ? PolicyResult.Allow() : PolicyResult.DenyAsNotFound("No such post."),
        _ => false,
    };

    public PolicyResult? Authorize(M24GateUser user, string ability) => ability switch
    {
        "create" => user.Admin ? true : PolicyResult.Denied("Only admins.", "admins_only"),
        _ => null,
    };
}

/// <summary>
/// M24: the gates case table. Each case in <c>conformance/m24-laravel/laravel.php</c> is set up here the same way and
/// checked through LaraNet's gate: the answer (<c>inspect</c>), and the JSON response <c>authorize</c>'s exception
/// renders to, must be Laravel's.
/// </summary>
public sealed class GateConformanceM24Tests
{
    private static readonly M24GateUser Owner = new(1);
    private static readonly M24GateUser Other = new(2);
    private static readonly M24GateUser AdminUser = new(3, true);
    private static readonly M24GateUser PolicyAdmin = new(99);
    private static readonly M24GatePost Post = new(1);

    private enum Arg { None, Post, PostType }

    private sealed record Case(Action<Gate<M24GateUser>> Setup, M24GateUser? User, string Ability, Arg Argument, bool Policy = false);

    private static Case Plain(Action<Gate<M24GateUser>> setup, M24GateUser? user = null, string ability = "a") => new(setup, user ?? Owner, ability, Arg.None);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["true"] = Plain(g => g.Define("a", u => true)),
        ["false"] = Plain(g => g.Define("a", u => false)),
        ["null_result"] = Plain(g => g.Define("a", u => null)),
        ["undefined"] = Plain(g => { }, ability: "missing"),
        ["guest_not_allowed"] = new(g => g.Define("a", u => true), null, "a", Arg.None),
        ["guest_allowed"] = new(g => g.DefineAllowingGuests("a", u => u is null), null, "a", Arg.None),
        ["with_argument"] = new(g => g.Define<M24GatePost>("edit", (u, p) => u.Id == p.UserId), Owner, "edit", Arg.Post),
        ["with_argument_denied"] = new(g => g.Define<M24GatePost>("edit", (u, p) => u.Id == p.UserId), Other, "edit", Arg.Post),
        ["deny_message_code"] = Plain(g => g.Define("a", u => PolicyResult.Denied("Nope.", "nope_code"))),
        ["deny_no_message"] = Plain(g => g.Define("a", u => PolicyResult.Denied())),
        ["deny_with_status"] = Plain(g => g.Define("a", u => PolicyResult.DenyWithStatus(418))),
        ["deny_with_status_message"] = Plain(g => g.Define("a", u => PolicyResult.DenyWithStatus(409, "Conflicting."))),
        ["deny_as_not_found"] = Plain(g => g.Define("a", u => PolicyResult.DenyAsNotFound())),
        ["deny_as_not_found_message"] = Plain(g => g.Define("a", u => PolicyResult.DenyAsNotFound("Gone.", "gone"))),
        ["deny_then_as_not_found"] = Plain(g => g.Define("a", u => PolicyResult.Denied("Hidden.").AsNotFound())),
        ["allow_message"] = Plain(g => g.Define("a", u => PolicyResult.Allow("Fine.", "ok_code"))),
        ["before_true_overrides"] = Plain(g => g.Before((u, a) => true).Define("a", u => false)),
        ["before_false_overrides"] = Plain(g => g.Before((u, a) => false).Define("a", u => true)),
        ["before_null_falls_through"] = Plain(g => g.Before((u, a) => null).Define("a", u => true)),
        ["before_first_non_null_wins"] = Plain(g => g
            .Before((u, a) => null)
            .Before((u, a) => PolicyResult.Denied("Second before."))
            .Before((u, a) => true)
            .Define("a", u => true)),
        ["before_admin_bypass"] = Plain(g => g.Before((u, a) => u.Admin ? true : null).Define("a", u => false), AdminUser),
        ["before_skipped_for_guest"] = new(g => g.Before((u, a) => true).DefineAllowingGuests("a", u => false), null, "a", Arg.None),
        ["before_guest_allowed"] = new(g => g.BeforeAllowingGuests((u, a) => true).DefineAllowingGuests("a", u => false), null, "a", Arg.None),
        ["after_answers_null"] = Plain(g => g.Define("a", u => null).After((u, a, r) => true)),
        ["after_answers_undefined"] = Plain(g => g.After((u, a, r) => true), ability: "missing"),
        ["after_cannot_override_false"] = Plain(g => g.Define("a", u => false).After((u, a, r) => true)),
        ["after_cannot_override_true"] = Plain(g => g.Define("a", u => true).After((u, a, r) => false)),
        ["after_sees_before"] = Plain(g => g.Before((u, a) => false).After((u, a, r) => true)),
        ["default_denial_on_false"] = Plain(g => g.DefaultDenialResponse(PolicyResult.DenyAsNotFound()).Define("a", u => false)),
        ["default_denial_on_undefined"] = Plain(g => g.DefaultDenialResponse(PolicyResult.DenyWithStatus(401, "Sign in.")), ability: "missing"),
        ["default_denial_keeps_response"] = Plain(g => g.DefaultDenialResponse(PolicyResult.DenyAsNotFound()).Define("a", u => PolicyResult.Denied("Own message."))),
        ["callback_throws_authorization"] = Plain(g => g.Define("a", PolicyResult? (u) => throw new AuthorizationException("Thrown inside.", "thrown_code"))),
        ["policy_allows_owner"] = new(g => { }, Owner, "update", Arg.Post, Policy: true),
        ["policy_denies_other"] = new(g => { }, Other, "update", Arg.Post, Policy: true),
        ["policy_before"] = new(g => { }, PolicyAdmin, "update", Arg.Post, Policy: true),
        ["policy_response"] = new(g => { }, Other, "delete", Arg.Post, Policy: true),
        ["policy_guest"] = new(g => { }, null, "update", Arg.Post, Policy: true),
        ["gate_before_applies_to_policy"] = new(g => g.Before((u, a) => u.Admin ? true : null), AdminUser, "update", Arg.Post, Policy: true),
        ["gate_after_on_policy"] = new(g => g.After((u, a, r) => true), Other, "update", Arg.Post, Policy: true),
        ["policy_without_model_allowed"] = new(g => { }, AdminUser, "create", Arg.PostType, Policy: true),
        ["policy_without_model_denied"] = new(g => { }, Owner, "create", Arg.PostType, Policy: true),
    };

    private static ServiceProvider Services(Case c)
    {
        var services = new ServiceCollection().AddGate<M24GateUser>(c.Setup);
        if (c.Policy)
            services.AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>();
        return services.BuildServiceProvider();
    }

    private static PolicyResult Inspect(IServiceProvider services, Case c)
    {
        var gate = services.GateFor(c.User);
        return c.Argument switch
        {
            Arg.Post => gate.Inspect(c.Ability, Post),
            Arg.PostType => gate.InspectFor<M24GatePost>(c.Ability),
            _ => gate.Inspect(c.Ability),
        };
    }

    [Fact]
    public void Every_recorded_case_is_mirrored()
        => Assert.Equal(
            M24Recording.Section("gates")["cases"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal),
            Cases.Keys.Order(StringComparer.Ordinal));

    [Fact]
    public async Task Gates_and_policies_give_laravels_answers()
    {
        var failures = new List<string>();
        foreach (var (name, expected) in M24Recording.Section("gates")["cases"]!.AsObject())
        {
            var c = Cases[name];
            await using var services = Services(c);
            var result = Inspect(services, c);
            Check(name, "allowed", expected!["allowed"]!.GetValue<bool>(), result.IsAllowed);
            Check(name, "message", expected["message"]?.GetValue<string>(), result.Message);
            Check(name, "code", expected["code"]?.GetValue<string>(), result.Code as string);
            Check(name, "status", expected["status"]?.GetValue<int>(), result.Status);

            // authorize(): the exception it throws, rendered as JSON by the handler.
            if (expected["http"] is JsonObject http)
            {
                var error = Assert.Throws<AuthorizationException>(() => result.Authorize());
                var request = M24Http.JsonRequest(services);
                var response = await ExceptionHandler.For(services).RenderAsync(request, error);
                Check(name, "http status", http["status"]!.GetValue<int>(), response.StatusCode);
                Check(name, "http body", http["body"]!.GetValue<string>(), await M24Http.BodyAsync(response));
            }
            else
            {
                Check(name, "authorize", true, result.IsAllowed);
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));

        void Check<T>(string name, string what, T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                failures.Add($"{name} {what}: expected {expected?.ToString() ?? "null"}, got {actual?.ToString() ?? "null"}");
        }
    }

    [Fact]
    public async Task Any_none_and_check_match_laravel()
    {
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define("yes", u => true).Define("no", u => false))
            .BuildServiceProvider();
        var gate = services.GateFor(Owner);
        foreach (var item in M24Recording.Section("gates")["lists"]!.AsArray())
        {
            var abilities = item!["abilities"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            var label = "[" + string.Join(",", abilities) + "]";
            Assert.True(item["any"]!.GetValue<bool>() == gate.Any(abilities), "any " + label);
            Assert.True(item["none"]!.GetValue<bool>() == gate.None(abilities), "none " + label);
            Assert.True(item["check"]!.GetValue<bool>() == gate.Check(abilities), "check " + label);
        }
    }
}
