using System.Text.Json.Nodes;
using LaraNet.Notifications;
using LaraNet.Testing.Fakes;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class VerificationNotificationTest
{
    [Fact]
    public async Task Sends_Verification_Notification()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var notifications = LaraNet.Testing.Fakes.Notification.Fake(env.App);
        var user = await env.SeedUserAsync(verified: false);

        var res = await env.App.ActingAs(user).PostJsonAsync("/email/verification-notification", new JsonObject());
        res.AssertStatus(302);
        notifications.AssertSentTo<VerifyEmail>(user);
    }

    [Fact]
    public async Task Does_Not_Send_Verification_Notification_If_Email_Is_Verified()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var notifications = LaraNet.Testing.Fakes.Notification.Fake(env.App);
        var user = await env.SeedUserAsync(verified: true);

        var res = await env.App.ActingAs(user).PostJsonAsync("/email/verification-notification", new JsonObject());
        res.AssertRedirect("/dashboard");
        notifications.AssertNothingSent();
    }

    [Fact]
    public async Task Verification_Notification_Is_Rate_Limited_After_Six_Requests()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        LaraNet.Testing.Fakes.Notification.Fake(env.App);
        var user = await env.SeedUserAsync("throttle-verify@example.com", verified: false);

        for (var i = 0; i < 6; i++)
            (await env.App.ActingAs(user).PostJsonAsync("/email/verification-notification", new JsonObject())).AssertStatus(302);

        (await env.App.ActingAs(user).PostJsonAsync("/email/verification-notification", new JsonObject())).AssertStatus(429);
    }
}
