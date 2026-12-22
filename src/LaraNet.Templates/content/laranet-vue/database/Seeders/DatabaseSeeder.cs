using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Data.Seeding;
using LaraNetVue.Database.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNetVue.Database.Seeders;

/// <summary>
/// Run with <c>dotnet run -- db:seed</c> (registered with <c>AddSeeder</c> in <c>AppServiceProvider</c>). It creates the
/// Test User of Laravel's starter kit once; edit it to create your own first user, which is how an application started
/// with <c>--noRegister</c> gets its first account. It never creates the well-known <c>test@example.com</c> / <c>password</c>
/// account in <c>production</c>: do not run the shipped seeder there, create the first real user instead (see the starter kit guide).
/// </summary>
public sealed class DatabaseSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        if (Services.GetService<ApplicationEnvironment>()?.Name is { } environment && string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            Services.GetService<ILoggerFactory>()?.CreateLogger<DatabaseSeeder>().LogWarning(
                "The environment is production, so the Test User (test@example.com, password \"password\") is not created. Create your first real user instead.");
            // db:seed prints this after the task line; a logger alone may reach no console, and "DONE" would suggest the user exists.
            Notice("The environment is production, so the Test User (test@example.com) was not created. Create your first real user instead (see the starter kit guide).");
            return;
        }

        var db = Db<AppDbContext>();
        if (await db.Users.AnyAsync(u => u.Email == "test@example.com", ct).ConfigureAwait(false))
            return;

        db.Users.Add(UserFactory.Create(
            name: "Test User",
            email: "test@example.com",
            password: "password",
            verified: true,
            hasher: Services.GetRequiredService<IHasher>()));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
