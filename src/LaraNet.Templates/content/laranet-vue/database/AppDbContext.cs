using LaraNetVue.App.Models;
using Microsoft.EntityFrameworkCore;

namespace LaraNetVue.Database;

/// <summary>
/// Entity Framework Core context holding Laravel's starter-kit tables:
/// <c>users</c>, <c>password_reset_tokens</c>, <c>sessions</c>, <c>cache</c>, <c>cache_locks</c>,
/// <c>jobs</c>, <c>job_batches</c>, and <c>failed_jobs</c>.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<PasswordResetTokenRow> PasswordResetTokens => Set<PasswordResetTokenRow>();
    public DbSet<SessionRow> Sessions => Set<SessionRow>();
    public DbSet<CacheRow> Cache => Set<CacheRow>();
    public DbSet<CacheLockRow> CacheLocks => Set<CacheLockRow>();
    public DbSet<JobRow> Jobs => Set<JobRow>();
    public DbSet<JobBatchRow> JobBatches => Set<JobBatchRow>();
    public DbSet<FailedJobRow> FailedJobs => Set<FailedJobRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(b =>
        {
            b.ToTable("users");
            b.HasKey(u => u.Id);
            b.Property(u => u.Id).HasColumnName("id");
            b.Property(u => u.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            b.Property(u => u.Email).HasColumnName("email").HasMaxLength(255).IsRequired();
            b.HasIndex(u => u.Email).IsUnique();
            b.Property(u => u.EmailVerifiedAt).HasColumnName("email_verified_at");
            b.Property(u => u.Password).HasColumnName("password").HasMaxLength(255).IsRequired();
            b.Property(u => u.RememberToken).HasColumnName("remember_token").HasMaxLength(100);
            b.Property(u => u.TwoFactorSecret).HasColumnName("two_factor_secret");
            b.Property(u => u.TwoFactorRecoveryCodes).HasColumnName("two_factor_recovery_codes");
            b.Property(u => u.TwoFactorConfirmedAt).HasColumnName("two_factor_confirmed_at");
            b.Property(u => u.CreatedAt).HasColumnName("created_at");
            b.Property(u => u.UpdatedAt).HasColumnName("updated_at");
        });

        modelBuilder.Entity<PasswordResetTokenRow>(b =>
        {
            b.ToTable("password_reset_tokens");
            b.HasKey(r => r.Email);
            b.Property(r => r.Email).HasColumnName("email").HasMaxLength(255);
            b.Property(r => r.Token).HasColumnName("token").HasMaxLength(255).IsRequired();
#if (usePostgres)
            b.Property(r => r.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone");
#else
            b.Property(r => r.CreatedAt).HasColumnName("created_at");
#endif
        });

        modelBuilder.Entity<SessionRow>(b =>
        {
            b.ToTable("sessions");
            b.HasKey(s => s.Id);
            b.Property(s => s.Id).HasColumnName("id").HasMaxLength(255);
            b.Property(s => s.Payload).HasColumnName("payload").IsRequired();
            b.Property(s => s.LastActivityAt).HasColumnName("last_activity_at").IsRequired();
            b.Property(s => s.ExpiresAt).HasColumnName("expires_at").IsRequired();
            b.HasIndex(s => s.ExpiresAt).HasDatabaseName("ix_sessions_expires_at");
        });

        modelBuilder.Entity<CacheRow>(b =>
        {
            b.ToTable("cache");
            b.HasKey(c => c.Key);
            b.Property(c => c.Key).HasColumnName("key").HasMaxLength(255);
            b.Property(c => c.Value).HasColumnName("value").IsRequired();
            b.Property(c => c.Expiration).HasColumnName("expiration");
        });

        modelBuilder.Entity<CacheLockRow>(b =>
        {
            b.ToTable("cache_locks");
            b.HasKey(c => c.Key);
            b.Property(c => c.Key).HasColumnName("key").HasMaxLength(255);
            b.Property(c => c.Owner).HasColumnName("owner").HasMaxLength(255).IsRequired();
            b.Property(c => c.Expiration).HasColumnName("expiration");
        });

        modelBuilder.Entity<JobRow>(b =>
        {
            b.ToTable("jobs");
            b.HasKey(j => j.Id);
            b.Property(j => j.Id).HasColumnName("id");
            b.Property(j => j.Queue).HasColumnName("queue").HasMaxLength(255).IsRequired();
            b.HasIndex(j => j.Queue).HasDatabaseName("jobs_queue_index");
            b.Property(j => j.Payload).HasColumnName("payload").IsRequired();
            b.Property(j => j.Attempts).HasColumnName("attempts");
            b.Property(j => j.ReservedAt).HasColumnName("reserved_at");
            b.Property(j => j.AvailableAt).HasColumnName("available_at");
            b.Property(j => j.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<JobBatchRow>(b =>
        {
            b.ToTable("job_batches");
            b.HasKey(j => j.Id);
            b.Property(j => j.Id).HasColumnName("id").HasMaxLength(255);
            b.Property(j => j.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            b.Property(j => j.TotalJobs).HasColumnName("total_jobs");
            b.Property(j => j.PendingJobs).HasColumnName("pending_jobs");
            b.Property(j => j.FailedJobs).HasColumnName("failed_jobs");
            b.Property(j => j.FailedJobIds).HasColumnName("failed_job_ids").IsRequired();
            b.Property(j => j.Options).HasColumnName("options");
            b.Property(j => j.CancelledAt).HasColumnName("cancelled_at");
            b.Property(j => j.CreatedAt).HasColumnName("created_at");
            b.Property(j => j.FinishedAt).HasColumnName("finished_at");
        });

        modelBuilder.Entity<FailedJobRow>(b =>
        {
            b.ToTable("failed_jobs");
            b.HasKey(f => f.Id);
            b.Property(f => f.Id).HasColumnName("id");
            b.Property(f => f.Uuid).HasColumnName("uuid").HasMaxLength(255).IsRequired();
            b.HasIndex(f => f.Uuid).IsUnique();
            b.Property(f => f.Connection).HasColumnName("connection").IsRequired();
            b.Property(f => f.Queue).HasColumnName("queue").IsRequired();
            b.Property(f => f.Payload).HasColumnName("payload").IsRequired();
            b.Property(f => f.Exception).HasColumnName("exception").IsRequired();
            b.Property(f => f.FailedAt).HasColumnName("failed_at").IsRequired();
        });
    }
}

public sealed class PasswordResetTokenRow
{
    public string Email { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
#if (usePostgres)
    public DateTime? CreatedAt { get; set; }
#else
    public string? CreatedAt { get; set; }
#endif
}

public sealed class SessionRow
{
    public string Id { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
#if (usePostgres)
    public DateTimeOffset LastActivityAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
#else
    public string LastActivityAt { get; set; } = string.Empty;
    public string ExpiresAt { get; set; } = string.Empty;
#endif
}

public sealed class CacheRow
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public long Expiration { get; set; }
}

public sealed class CacheLockRow
{
    public string Key { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public long Expiration { get; set; }
}

public sealed class JobRow
{
    public long Id { get; set; }
    public string Queue { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public long? ReservedAt { get; set; }
    public long AvailableAt { get; set; }
    public long CreatedAt { get; set; }
}

public sealed class JobBatchRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int TotalJobs { get; set; }
    public int PendingJobs { get; set; }
    public int FailedJobs { get; set; }
    public string FailedJobIds { get; set; } = string.Empty;
    public string? Options { get; set; }
    public long? CancelledAt { get; set; }
    public long CreatedAt { get; set; }
    public long? FinishedAt { get; set; }
}

public sealed class FailedJobRow
{
    public long Id { get; set; }
    public string Uuid { get; set; } = string.Empty;
    public string Connection { get; set; } = string.Empty;
    public string Queue { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public string Exception { get; set; } = string.Empty;
#if (usePostgres)
    public DateTimeOffset FailedAt { get; set; }
#else
    public string FailedAt { get; set; } = string.Empty;
#endif
}
