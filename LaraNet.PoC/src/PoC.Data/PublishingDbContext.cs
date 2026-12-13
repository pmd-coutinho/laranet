using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PoC.Data;

public sealed class PublishingDbContext(DbContextOptions<PublishingDbContext> options) : DbContext(options)
{
    public DbSet<PostEntity> Posts => Set<PostEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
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

            entity.Property(e => e.CreatedAtUtc)
                .HasColumnName("created_at_utc")
                .HasDefaultValueSql("now()")
                .IsRequired();

            entity.HasIndex(e => e.Slug)
                .IsUnique()
                .HasDatabaseName("ix_posts_slug");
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
