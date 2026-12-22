using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Data.Cli;
using LaraNet.Data.Seeding;
using LaraNetVue.Database.Seeders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature;

/// <summary>
/// The shipped seeder creates Laravel's starter-kit Test User (<c>test@example.com</c> / <c>password</c>), which is a well-known
/// credential: never in <c>production</c>.
/// </summary>
public sealed class DatabaseSeederTest
{
    private static async Task<int> TestUsers(StarterKitTestApp env)
    {
        using var scope = env.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LaraNetVue.Database.AppDbContext>().Users.CountAsync(u => u.Email == "test@example.com");
    }

    [Theory]
    [InlineData("local")]
    [InlineData("testing")]
    public async Task The_Seeder_Creates_The_Test_User_Once_Outside_Production(string environment)
    {
        await using var env = await StarterKitTestApp.CreateAsync(environment: environment);
        await Seeder.RunAsync<DatabaseSeeder>(env.Services);
        await Seeder.RunAsync<DatabaseSeeder>(env.Services);
        Assert.Equal(1, await TestUsers(env));
    }

    [Theory]
    [InlineData("production")]
    [InlineData("Production")]
    public async Task The_Seeder_Does_Not_Create_The_Test_User_In_Production(string environment)
    {
        await using var env = await StarterKitTestApp.CreateAsync(environment: environment);
        await Seeder.RunAsync<DatabaseSeeder>(env.Services);
        Assert.Equal(0, await TestUsers(env));
    }

    // db:seed --force on a production server must not end in a plain DONE that suggests the Test User exists.
    [Fact]
    public async Task Db_Seed_In_Production_Says_That_The_Test_User_Was_Not_Created()
    {
        // The seeder returns before it touches the database in production, so the command needs no more than the seeder and the environment.
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("production"));
        services.AddSeeder<DatabaseSeeder>();
        await using var provider = services.BuildServiceProvider();
        var artisan = new Artisan(provider, provider.GetServices<CommandDescriptor>());
        var output = ConsoleOutput.Buffered(width: 100);
        var code = await artisan.RunAsync(["db:seed", "--force"], output, new StringReader(""));
        var text = output.Fetch();
        Assert.True(code == 0, text);
        Assert.Contains("was not created", text, StringComparison.Ordinal);
    }
}
