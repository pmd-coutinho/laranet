using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Publishing.Data.Migrations;

/// <summary>
/// M17 phase 2: authors become Laravel users that can register, reset their password and verify their email. Adds
/// the <c>password</c>, <c>remember_token</c> and <c>email_verified_at</c> columns of Laravel's <c>users</c> table, and
/// Laravel's <c>password_reset_tokens</c> table (<c>0001_01_01_000000_create_users_table.php</c>). The existing authors
/// get the demo password and count as verified, so they sign in as before. Not part of the EF model (the account
/// provider and the token repository use plain SQL), so the model snapshot does not change.
/// </summary>
public partial class AddAuthorAccounts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql($"""
            ALTER TABLE authors ADD COLUMN password varchar(255) NULL;
            ALTER TABLE authors ADD COLUMN remember_token varchar(100) NULL;
            ALTER TABLE authors ADD COLUMN email_verified_at timestamp(0) with time zone NULL;
            UPDATE authors SET password = '{PostDatabaseInitializer.DemoPasswordHash}', email_verified_at = now();
            CREATE TABLE password_reset_tokens (
                email varchar(255) NOT NULL PRIMARY KEY,
                token varchar(255) NOT NULL,
                created_at timestamp(0) without time zone NULL
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE IF EXISTS password_reset_tokens;
            ALTER TABLE authors DROP COLUMN IF EXISTS email_verified_at;
            ALTER TABLE authors DROP COLUMN IF EXISTS remember_token;
            ALTER TABLE authors DROP COLUMN IF EXISTS password;
            """);
    }
}
