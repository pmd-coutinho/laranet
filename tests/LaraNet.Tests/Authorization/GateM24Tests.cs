using LaraNet.Core.Auth;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Authorization;

/// <summary>
/// M24: the gate's own rules beyond the shared case table: deny by default, exceptions never allow, Before returning
/// null falls through, the facade methods, events, and a check that allocates little.
/// </summary>
public sealed class GateM24Tests
{
    private static readonly M24GateUser Owner = new(1);
    private static readonly M24GateUser AdminUser = new(3, true);

    private static ServiceProvider Services(Action<Gate<M24GateUser>> define) => new ServiceCollection().AddGate(define).BuildServiceProvider();

    [Fact]
    public void Undefined_abilities_deny()
    {
        using var services = Services(_ => { });
        var gate = services.GateFor(Owner);
        Assert.True(gate.Denies("anything"));
        Assert.False(gate.Allows("anything"));
        Assert.False(gate.Has("anything"));
        var error = Assert.Throws<AuthorizationException>(() => gate.Authorize("anything"));
        Assert.Equal("This action is unauthorized.", error.Message);
    }

    [Fact]
    public void Exceptions_in_a_gate_never_allow()
    {
        using var services = Services(g => g
            .Define("throws", PolicyResult? (u) => throw new InvalidOperationException("bug"))
            .Before((u, a) => a == "before-throws" ? throw new InvalidOperationException("bug") : null)
            .Define("before-throws", u => true)
            .After((u, a, r) => a == "after-throws" ? throw new InvalidOperationException("bug") : null)
            .Define("after-throws", u => true));
        var gate = services.GateFor(Owner);
        // Not an AuthorizationException: it propagates (a 500), never a silent allow.
        Assert.Throws<InvalidOperationException>(() => gate.Allows("throws"));
        Assert.Throws<InvalidOperationException>(() => gate.Allows("before-throws"));
        Assert.Throws<InvalidOperationException>(() => gate.Allows("after-throws"));
    }

    [Fact]
    public void Before_returning_null_falls_through()
    {
        var calls = 0;
        using var services = Services(g => g
            .Before((u, a) => { calls++; return null; })
            .Define("yes", u => true)
            .Define("no", u => false));
        var gate = services.GateFor(Owner);
        Assert.True(gate.Allows("yes"));
        Assert.False(gate.Allows("no"));
        Assert.False(gate.Allows("missing"));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Guests_reach_only_abilities_that_allow_them()
    {
        using var services = Services(g => g
            .Define("members", u => true)
            .DefineAllowingGuests("public", u => true)
            .DefineAllowingGuests<string>("guest-with-argument", (u, s) => u is null && s == "x"));
        var guest = services.GateFor(null);
        Assert.False(guest.Allows("members"));
        Assert.True(guest.Allows("public"));
        Assert.True(guest.Allows("guest-with-argument", "x"));
    }

    [Fact]
    public void Facade_methods()
    {
        using var services = Services(g => g
            .Define("yes", u => true)
            .Define("no", u => PolicyResult.Denied("No.", "no_code"))
            .Define<int>("below", (u, limit) => u.Id < limit)
            .Define<int, int>("between", (u, low, high) => u.Id > low && u.Id < high));
        var gate = services.GateFor(Owner);
        Assert.True(gate.Has("yes", "no"));
        Assert.False(gate.Has("yes", "missing"));
        Assert.True(gate.Allows("below", 5));
        Assert.True(gate.Denies("below", 1));
        Assert.True(gate.Allows("between", 0, 2));
        Assert.True(gate.Any("no", "yes"));
        Assert.True(gate.None("no", "missing"));
        Assert.False(gate.Check("yes", "no"));
        Assert.True(gate.Check(["below"], 9));
        var denied = gate.Inspect("no");
        Assert.Equal("No.", denied.Message);
        Assert.Equal("no_code", denied.Code);
        var error = Assert.Throws<AuthorizationException>(() => gate.Authorize("no"));
        Assert.Equal("No.", error.Message);
        Assert.Equal("no_code", error.Code);
        Assert.True(gate.ForUser(AdminUser).Allows("yes"));
        Assert.True(gate.AllowIf(true).IsAllowed);
        Assert.Throws<AuthorizationException>(() => gate.AllowIf(false, "Off."));
        Assert.Throws<AuthorizationException>(() => gate.DenyIf(true));
    }

    [Fact]
    public void Wrong_arguments_are_errors_not_denials()
    {
        using var services = Services(g => g.Define<int>("below", (u, limit) => u.Id < limit));
        var gate = services.GateFor(Owner);
        Assert.Throws<ArgumentException>(() => gate.Allows("below"));
        Assert.Throws<ArgumentException>(() => gate.Allows("below", "text"));
        // A user of another type is a configuration error.
        Assert.Throws<InvalidOperationException>(() => services.GateFor("not a user").Allows("below", 1));
    }

    [Fact]
    public void Gate_evaluated_is_dispatched()
    {
        var seen = new List<GateEvaluated>();
        var collection = new ServiceCollection().AddGate<M24GateUser>(g => g.Define("yes", u => true));
        collection.AddEvents(events => events.Listen<GateEvaluated>(e => seen.Add(e)));
        using var services = collection.BuildServiceProvider();
        Assert.True(services.GateFor(Owner).Allows("yes"));
        var evaluated = Assert.Single(seen);
        Assert.Equal("yes", evaluated.Ability);
        Assert.Same(Owner, evaluated.User);
        Assert.True(evaluated.Result!.Value.IsAllowed);
    }

    [Fact]
    public void One_gate_per_application()
    {
        var collection = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define("a", u => true))
            .AddGate<M24GateUser>(g => g.Define("b", u => true));
        using var services = collection.BuildServiceProvider();
        Assert.True(services.GateFor(Owner).Has("a", "b"));
        Assert.Throws<InvalidOperationException>(() => collection.AddGate<string>());
    }

    [Fact]
    public void A_gate_check_allocates_little()
    {
        using var services = Services(g => g
            .Before((u, a) => u.Admin ? true : null)
            .Define("edit", u => u.Id == 1)
            .Define<M24GatePost>("update", (u, p) => u.Id == p.UserId));
        var post = new M24GatePost(1);
        var gate = services.GateFor(Owner);
        for (var i = 0; i < 1000; i++)
        {
            _ = gate.Allows("edit");
            _ = gate.Allows("update", post);
        }
        var perCheck = double.MaxValue;
        for (var round = 0; round < 5; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                _ = gate.Allows("edit");
                _ = gate.Allows("update", post);
            }
            perCheck = Math.Min(perCheck, (GC.GetAllocatedBytesForCurrentThread() - before) / 2000.0);
        }
        // A check is a dictionary lookup and delegate calls; nothing is boxed or listed (no GateEvaluated listener).
        Assert.True(perCheck <= 8, $"A gate check allocated {perCheck} bytes.");
    }
}
