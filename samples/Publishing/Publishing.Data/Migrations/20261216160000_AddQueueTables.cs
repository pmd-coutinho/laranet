using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Publishing.Data.Migrations;

/// <summary>
/// M16: Laravel's <c>jobs</c>, <c>failed_jobs</c> and <c>job_batches</c> tables (<c>make:queue-table</c>,
/// <c>make:queue-failed-table</c>, <c>make:queue-batches-table</c>), used by LaraNet.Core's <c>DatabaseQueue</c>,
/// <c>DatabaseFailedJobProvider</c> and <c>DatabaseBatchRepository</c>. Not part of the EF model (the queue uses plain
/// SQL), so the model snapshot does not change. Times are Unix seconds in bigint, as in M13's cache tables.
/// </summary>
public partial class AddQueueTables : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE jobs (
                id bigserial PRIMARY KEY,
                queue varchar(255) NOT NULL,
                payload text NOT NULL,
                attempts smallint NOT NULL,
                reserved_at bigint NULL,
                available_at bigint NOT NULL,
                created_at bigint NOT NULL
            );
            CREATE INDEX jobs_queue_index ON jobs (queue);
            CREATE TABLE failed_jobs (
                id bigserial PRIMARY KEY,
                uuid varchar(255) NOT NULL UNIQUE,
                connection text NOT NULL,
                queue text NOT NULL,
                payload text NOT NULL,
                exception text NOT NULL,
                failed_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE TABLE job_batches (
                id varchar(255) PRIMARY KEY,
                name varchar(255) NOT NULL,
                total_jobs integer NOT NULL,
                pending_jobs integer NOT NULL,
                failed_jobs integer NOT NULL,
                failed_job_ids text NOT NULL,
                options text NULL,
                cancelled_at bigint NULL,
                created_at bigint NOT NULL,
                finished_at bigint NULL
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS job_batches; DROP TABLE IF EXISTS failed_jobs; DROP TABLE IF EXISTS jobs;");
    }
}
