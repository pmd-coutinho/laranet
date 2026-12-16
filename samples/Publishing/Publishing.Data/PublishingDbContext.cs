using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Publishing.Data;

public sealed class PublishingDbContext(DbContextOptions<PublishingDbContext> options) : DbContext(options)
{
    public DbSet<AuthorEntity> Authors => Set<AuthorEntity>();
    public DbSet<PostEntity> Posts => Set<PostEntity>();
    public DbSet<PostEventEntity> PostEvents => Set<PostEventEntity>();
    public DbSet<PostNotificationEntity> PostNotifications => Set<PostNotificationEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AuthorEntity>(entity =>
        {
            entity.ToTable("authors");
            entity.HasKey(e => e.Id).HasName("pk_authors");

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .UseIdentityByDefaultColumn();

            entity.Property(e => e.Name)
                .HasColumnName("name")
                .HasMaxLength(120)
                .IsRequired();

            entity.Property(e => e.Email)
                .HasColumnName("email")
                .HasMaxLength(200)
                .IsRequired();

            entity.HasIndex(e => e.Email)
                .IsUnique()
                .HasDatabaseName("ix_authors_email");
        });

        modelBuilder.Entity<PostEntity>(entity =>
        {
            entity.ToTable("posts");
            entity.HasKey(e => e.Id).HasName("pk_posts");

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .UseIdentityByDefaultColumn();

            entity.Property(e => e.Slug)
                .HasColumnName("slug")
                .HasMaxLength(160)
                .IsRequired();

            entity.Property(e => e.Title)
                .HasColumnName("title")
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.Body)
                .HasColumnName("body")
                .IsRequired();

            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasDefaultValue(PostStatus.Draft)
                .IsRequired();

            entity.Property(e => e.AuthorId)
                .HasColumnName("author_id")
                .HasDefaultValue(PostDatabaseInitializer.DefaultAuthorId)
                .IsRequired();

            entity.Property(e => e.CreatedAtUtc)
                .HasColumnName("created_at_utc")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.Property(e => e.PublishedAtUtc)
                .HasColumnName("published_at_utc");

            entity.HasOne(e => e.Author)
                .WithMany()
                .HasForeignKey(e => e.AuthorId)
                .HasConstraintName("fk_posts_authors_author_id")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => e.Slug)
                .IsUnique()
                .HasDatabaseName("ix_posts_slug");

            entity.HasIndex(e => e.AuthorId)
                .HasDatabaseName("ix_posts_author_id");

            entity.HasIndex(e => new { e.Status, e.CreatedAtUtc, e.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_posts_status_created_at_id");
        });

        modelBuilder.Entity<PostEventEntity>(entity =>
        {
            entity.ToTable("post_events");
            entity.HasKey(e => e.Id).HasName("pk_post_events");

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .UseIdentityByDefaultColumn();

            entity.Property(e => e.PostId)
                .HasColumnName("post_id")
                .IsRequired();

            entity.Property(e => e.EventType)
                .HasColumnName("event_type")
                .HasMaxLength(64)
                .IsRequired();

            entity.Property(e => e.OccurredAtUtc)
                .HasColumnName("occurred_at_utc")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.HasOne(e => e.Post)
                .WithMany()
                .HasForeignKey(e => e.PostId)
                .HasConstraintName("fk_post_events_posts_post_id")
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.PostId, e.EventType })
                .IsUnique()
                .HasDatabaseName("ix_post_events_post_id_event_type");
        });

        modelBuilder.Entity<PostNotificationEntity>(entity =>
        {
            entity.ToTable("post_notifications");
            entity.HasKey(e => e.Id).HasName("pk_post_notifications");

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .UseIdentityByDefaultColumn();

            entity.Property(e => e.EventId)
                .HasColumnName("event_id")
                .IsRequired();

            entity.Property(e => e.PostId)
                .HasColumnName("post_id")
                .IsRequired();

            entity.Property(e => e.NotificationType)
                .HasColumnName("notification_type")
                .HasMaxLength(64)
                .IsRequired();

            entity.Property(e => e.PostSlug)
                .HasColumnName("post_slug")
                .HasMaxLength(160)
                .IsRequired();

            entity.Property(e => e.PostTitle)
                .HasColumnName("post_title")
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasDefaultValue(NotificationStatus.Pending)
                .IsRequired();

            entity.Property(e => e.AttemptCount)
                .HasColumnName("attempt_count")
                .HasDefaultValue(0)
                .IsRequired();

            entity.Property(e => e.MaxAttempts)
                .HasColumnName("max_attempts")
                .HasDefaultValue(NotificationDefaults.MaxAttempts)
                .IsRequired();

            entity.Property(e => e.NextAttemptAtUtc)
                .HasColumnName("next_attempt_at_utc")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.Property(e => e.LockedUntilUtc)
                .HasColumnName("locked_until_utc");

            entity.Property(e => e.LastError)
                .HasColumnName("last_error")
                .HasMaxLength(1000);

            entity.Property(e => e.CreatedAtUtc)
                .HasColumnName("created_at_utc")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.Property(e => e.DeliveredAtUtc)
                .HasColumnName("delivered_at_utc");

            entity.HasOne(e => e.Post)
                .WithMany()
                .HasForeignKey(e => e.PostId)
                .HasConstraintName("fk_post_notifications_posts_post_id")
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => e.EventId)
                .IsUnique()
                .HasDatabaseName("ix_post_notifications_event_id");

            entity.HasIndex(e => new { e.PostId, e.NotificationType })
                .IsUnique()
                .HasDatabaseName("ix_post_notifications_post_id_notification_type");

            entity.HasIndex(e => new { e.Status, e.NextAttemptAtUtc, e.Id })
                .HasDatabaseName("ix_post_notifications_status_next_attempt_id");

            entity.HasIndex(e => new { e.Status, e.LockedUntilUtc })
                .HasDatabaseName("ix_post_notifications_status_locked_until");
        });
    }
}

public sealed class PublishingDbContextFactory : IDesignTimeDbContextFactory<PublishingDbContext>
{
    public PublishingDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_poc";
        var optionsBuilder = new DbContextOptionsBuilder<PublishingDbContext>();
        optionsBuilder.UseNpgsql(cs);
        return new PublishingDbContext(optionsBuilder.Options);
    }
}
