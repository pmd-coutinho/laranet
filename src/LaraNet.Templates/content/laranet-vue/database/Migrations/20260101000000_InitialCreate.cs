using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
#if (usePostgres)
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
#endif

#nullable disable

namespace LaraNetVue.Database.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20260101000000_InitialCreate")]
public partial class InitialCreate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "users",
            columns: table => new
            {
                id = table.Column<long>(nullable: false)
#if (usePostgres)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
#else
                    .Annotation("Sqlite:Autoincrement", true),
#endif
                name = table.Column<string>(maxLength: 255, nullable: false),
                email = table.Column<string>(maxLength: 255, nullable: false),
                email_verified_at = table.Column<DateTimeOffset>(nullable: true),
                password = table.Column<string>(maxLength: 255, nullable: false),
                remember_token = table.Column<string>(maxLength: 100, nullable: true),
                two_factor_secret = table.Column<string>(nullable: true),
                two_factor_recovery_codes = table.Column<string>(nullable: true),
                two_factor_confirmed_at = table.Column<DateTimeOffset>(nullable: true),
                created_at = table.Column<DateTimeOffset>(nullable: false),
                updated_at = table.Column<DateTimeOffset>(nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_users", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_users_email",
            table: "users",
            column: "email",
            unique: true);

        migrationBuilder.CreateTable(
            name: "password_reset_tokens",
            columns: table => new
            {
                email = table.Column<string>(maxLength: 255, nullable: false),
                token = table.Column<string>(maxLength: 255, nullable: false),
#if (usePostgres)
                created_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
#else
                created_at = table.Column<string>(nullable: true),
#endif
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_password_reset_tokens", x => x.email);
            });

        migrationBuilder.CreateTable(
            name: "sessions",
            columns: table => new
            {
                id = table.Column<string>(maxLength: 255, nullable: false),
                payload = table.Column<string>(nullable: false),
#if (usePostgres)
                last_activity_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
#else
                last_activity_at = table.Column<string>(nullable: false),
                expires_at = table.Column<string>(nullable: false),
#endif
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sessions", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_sessions_expires_at",
            table: "sessions",
            column: "expires_at");

        migrationBuilder.CreateTable(
            name: "cache",
            columns: table => new
            {
                key = table.Column<string>(maxLength: 255, nullable: false),
                value = table.Column<string>(nullable: false),
                expiration = table.Column<long>(nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cache", x => x.key);
            });

        migrationBuilder.CreateTable(
            name: "cache_locks",
            columns: table => new
            {
                key = table.Column<string>(maxLength: 255, nullable: false),
                owner = table.Column<string>(maxLength: 255, nullable: false),
                expiration = table.Column<long>(nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cache_locks", x => x.key);
            });

        migrationBuilder.CreateTable(
            name: "jobs",
            columns: table => new
            {
                id = table.Column<long>(nullable: false)
#if (usePostgres)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
#else
                    .Annotation("Sqlite:Autoincrement", true),
#endif
                queue = table.Column<string>(maxLength: 255, nullable: false),
                payload = table.Column<string>(nullable: false),
                attempts = table.Column<int>(nullable: false),
                reserved_at = table.Column<long>(nullable: true),
                available_at = table.Column<long>(nullable: false),
                created_at = table.Column<long>(nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "jobs_queue_index",
            table: "jobs",
            column: "queue");

        migrationBuilder.CreateTable(
            name: "job_batches",
            columns: table => new
            {
                id = table.Column<string>(maxLength: 255, nullable: false),
                name = table.Column<string>(maxLength: 255, nullable: false),
                total_jobs = table.Column<int>(nullable: false),
                pending_jobs = table.Column<int>(nullable: false),
                failed_jobs = table.Column<int>(nullable: false),
                failed_job_ids = table.Column<string>(nullable: false),
                options = table.Column<string>(nullable: true),
                cancelled_at = table.Column<long>(nullable: true),
                created_at = table.Column<long>(nullable: false),
                finished_at = table.Column<long>(nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_job_batches", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "failed_jobs",
            columns: table => new
            {
                id = table.Column<long>(nullable: false)
#if (usePostgres)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
#else
                    .Annotation("Sqlite:Autoincrement", true),
#endif
                uuid = table.Column<string>(maxLength: 255, nullable: false),
                connection = table.Column<string>(nullable: false),
                queue = table.Column<string>(nullable: false),
                payload = table.Column<string>(nullable: false),
                exception = table.Column<string>(nullable: false),
#if (usePostgres)
                failed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
#else
                failed_at = table.Column<string>(nullable: false),
#endif
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_failed_jobs", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_failed_jobs_uuid",
            table: "failed_jobs",
            column: "uuid",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("failed_jobs");
        migrationBuilder.DropTable("job_batches");
        migrationBuilder.DropTable("jobs");
        migrationBuilder.DropTable("cache_locks");
        migrationBuilder.DropTable("cache");
        migrationBuilder.DropTable("sessions");
        migrationBuilder.DropTable("password_reset_tokens");
        migrationBuilder.DropTable("users");
    }
}
