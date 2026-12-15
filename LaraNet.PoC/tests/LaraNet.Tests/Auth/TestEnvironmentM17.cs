using System.Runtime.CompilerServices;

namespace LaraNet.Tests.Auth;

/// <summary>
/// The test process runs as <c>APP_ENV=testing</c> unless an environment is set, as Laravel's <c>phpunit.xml</c> sets
/// it: applications built without an <c>APP_KEY</c> (the PoC's) then warn instead of failing <c>Build</c> (M17 m5).
/// </summary>
internal static class TestEnvironmentM17
{
#pragma warning disable CA2255 // The initializer sets up the test process, as phpunit.xml does.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void UseTestingEnvironment()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_ENV"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")))
            Environment.SetEnvironmentVariable("APP_ENV", "testing");
    }
}
