using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Publishing.Data.Migrations;

public partial class AddAuthorsAndPostEvents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "authors",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_authors", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "ix_authors_email",
            table: "authors",
            column: "email",
            unique: true);

        migrationBuilder.Sql(
            """
            INSERT INTO authors (id, name, email)
            VALUES (1, 'Ada Lovelace', 'ada@laranet.dev')
            ON CONFLICT (id) DO NOTHING;
            SELECT setval(pg_get_serial_sequence('authors', 'id'), (SELECT COALESCE(MAX(id), 1) FROM authors));
            """);

        migrationBuilder.AddColumn<int>(
            name: "author_id",
            table: "posts",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "published_at_utc",
            table: "posts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.Sql(
            "UPDATE posts SET published_at_utc = created_at_utc WHERE status = 'published' AND published_at_utc IS NULL;");

        migrationBuilder.CreateIndex(
            name: "ix_posts_author_id",
            table: "posts",
            column: "author_id");

        migrationBuilder.CreateIndex(
            name: "ix_posts_status_created_at_id",
            table: "posts",
            columns: new[] { "status", "created_at_utc", "id" },
            descending: new[] { false, true, true });

        migrationBuilder.AddForeignKey(
            name: "fk_posts_authors_author_id",
            table: "posts",
            column: "author_id",
            principalTable: "authors",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.CreateTable(
            name: "post_events",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                post_id = table.Column<int>(type: "integer", nullable: false),
                event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                occurred_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_post_events", x => x.id);
                table.ForeignKey(
                    name: "fk_post_events_posts_post_id",
                    column: x => x.post_id,
                    principalTable: "posts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_post_events_post_id_event_type",
            table: "post_events",
            columns: new[] { "post_id", "event_type" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "post_events");

        migrationBuilder.DropForeignKey(
            name: "fk_posts_authors_author_id",
            table: "posts");

        migrationBuilder.DropIndex(
            name: "ix_posts_author_id",
            table: "posts");

        migrationBuilder.DropIndex(
            name: "ix_posts_status_created_at_id",
            table: "posts");

        migrationBuilder.DropColumn(
            name: "author_id",
            table: "posts");

        migrationBuilder.DropColumn(
            name: "published_at_utc",
            table: "posts");

        migrationBuilder.DropTable(
            name: "authors");
    }
}
