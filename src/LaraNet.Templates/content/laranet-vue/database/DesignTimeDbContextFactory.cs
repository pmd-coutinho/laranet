using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LaraNetVue.Database;

/// <summary>Enables <c>dotnet ef migrations add</c> without booting the web server.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
#if (usePostgres)
        var cs = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet;Username=postgres";
        options.UseNpgsql(cs);
#else
        var dbPath = Path.Combine(Directory.GetCurrentDirectory(), "database", "database.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        options.UseSqlite($"Data Source={dbPath}");
#endif
        return new AppDbContext(options.Options);
    }
}
