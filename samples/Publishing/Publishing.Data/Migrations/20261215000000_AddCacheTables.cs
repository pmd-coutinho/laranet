using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Publishing.Data.Migrations;

/// <summary>
/// M13: Laravel's <c>cache</c> and <c>cache_locks</c> tables, used by LaraNet.Core's <c>DatabaseStore</c> and
/// <c>DatabaseLock</c>. Not part of the EF model (the store uses plain SQL), so the model snapshot does not change.
/// Expirations are Unix seconds, as in Laravel (bigint here rather than Laravel's integer).
/// </summary>
public partial class AddCacheTables : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE cache (
                key text PRIMARY KEY,
                value text NOT NULL,
                expiration bigint NOT NULL
            );
            CREATE INDEX ix_cache_expiration ON cache (expiration);
            CREATE TABLE cache_locks (
                key text PRIMARY KEY,
                owner text NOT NULL,
                expiration bigint NOT NULL
            );
            CREATE INDEX ix_cache_locks_expiration ON cache_locks (expiration);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS cache_locks; DROP TABLE IF EXISTS cache;");
    }
}
