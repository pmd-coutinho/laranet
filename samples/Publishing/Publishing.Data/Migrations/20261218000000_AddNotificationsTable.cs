using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Publishing.Data.Migrations;

/// <summary>
/// M18: Laravel's <c>notifications</c> table (<c>make:notifications-table</c>), written by the database notification
/// channel (LaraNet.Mail's <c>DatabaseNotifications</c>). <c>morphs('notifiable')</c> is a varchar type and a bigint id.
/// Not part of the EF model (the channel uses plain SQL), so the model snapshot does not change.
/// </summary>
public partial class AddNotificationsTable : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE notifications (
                id uuid PRIMARY KEY,
                type varchar(255) NOT NULL,
                notifiable_type varchar(255) NOT NULL,
                notifiable_id bigint NOT NULL,
                data text NOT NULL,
                read_at timestamp(0) without time zone NULL,
                created_at timestamp(0) without time zone NULL,
                updated_at timestamp(0) without time zone NULL
            );
            CREATE INDEX notifications_notifiable_type_notifiable_id_index ON notifications (notifiable_type, notifiable_id);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS notifications;");
    }
}
