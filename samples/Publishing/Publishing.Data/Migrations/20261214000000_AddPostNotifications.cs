using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Publishing.Data.Migrations;

public partial class AddPostNotifications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "post_notifications",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                event_id = table.Column<Guid>(type: "uuid", nullable: false),
                post_id = table.Column<int>(type: "integer", nullable: false),
                notification_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                post_slug = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                post_title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "pending"),
                attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                max_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 5),
                next_attempt_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                locked_until_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                delivered_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_post_notifications", x => x.id);
                table.ForeignKey(
                    name: "fk_post_notifications_posts_post_id",
                    column: x => x.post_id,
                    principalTable: "posts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_post_notifications_event_id",
            table: "post_notifications",
            column: "event_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_post_notifications_post_id_notification_type",
            table: "post_notifications",
            columns: new[] { "post_id", "notification_type" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_post_notifications_status_locked_until",
            table: "post_notifications",
            columns: new[] { "status", "locked_until_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_post_notifications_status_next_attempt_id",
            table: "post_notifications",
            columns: new[] { "status", "next_attempt_at_utc", "id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "post_notifications");
    }
}
