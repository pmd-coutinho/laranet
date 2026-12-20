using LaraNet.Core.Hashing;
using LaraNetVue.Database.Factories;
using Microsoft.EntityFrameworkCore;

namespace LaraNetVue.Database.Seeders;

public sealed class DatabaseSeeder(AppDbContext db, IHasher hasher)
{
    public async Task SeedAsync(CancellationToken ct = default)
    {
        if (await db.Users.AnyAsync(u => u.Email == "test@example.com", ct).ConfigureAwait(false))
            return;

        db.Users.Add(UserFactory.Create(
            name: "Test User",
            email: "test@example.com",
            password: "password",
            verified: true,
            hasher: hasher));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
