using Xunit;

namespace LaraNetVue.Tests.Feature;

public sealed class ExampleTest
{
    [Fact]
    public async Task Returns_A_Successful_Response()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/")).AssertOk();
    }
}
