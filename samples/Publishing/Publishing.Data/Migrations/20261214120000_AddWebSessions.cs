using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Publishing.Data.Migrations;

/// <summary>
/// M9: the table LaraNet.Data's PostgresSessionStore uses for browser sessions. It is not part of the EF model (the
/// store reads it with plain SQL), so the model snapshot does not change.
/// </summary>
public partial class AddWebSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE laranet_sessions (
                id text PRIMARY KEY,
                payload text NOT NULL,
                last_activity_at timestamptz NOT NULL,
                expires_at timestamptz NOT NULL
            );
            CREATE INDEX ix_laranet_sessions_expires_at ON laranet_sessions (expires_at);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS laranet_sessions;");
    }
}
