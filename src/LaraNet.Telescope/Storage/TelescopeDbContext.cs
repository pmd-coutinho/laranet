using Microsoft.EntityFrameworkCore;

namespace LaraNet.Telescope.Storage;

/// <summary>
/// EF Core entity for <c>telescope_entries</c>.
/// </summary>
public sealed class TelescopeEntryEntity
{
    public long Sequence { get; set; }
    public string Uuid { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string? FamilyHash { get; set; }
    public bool ShouldDisplayOnIndex { get; set; } = true;
    public string Type { get; set; } = string.Empty;
    public string Content { get; set; } = "{}";
    public DateTimeOffset? CreatedAt { get; set; }
    public List<TelescopeEntryTagEntity> Tags { get; set; } = [];
}

/// <summary>EF Core entity for <c>telescope_entries_tags</c>.</summary>
public sealed class TelescopeEntryTagEntity
{
    public string EntryUuid { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public TelescopeEntryEntity? Entry { get; set; }
}

/// <summary>EF Core entity for <c>telescope_monitoring</c>.</summary>
public sealed class TelescopeMonitoringEntity
{
    public string Tag { get; set; } = string.Empty;
}

/// <summary>
/// EF Core <see cref="DbContext"/> defining the exact 3-table Laravel Telescope schema
/// (<c>telescope_entries</c>, <c>telescope_entries_tags</c>, <c>telescope_monitoring</c>)
/// for both PostgreSQL and SQLite.
/// </summary>
public sealed class TelescopeDbContext(DbContextOptions<TelescopeDbContext> options) : DbContext(options)
{
    public DbSet<TelescopeEntryEntity> Entries => Set<TelescopeEntryEntity>();
    public DbSet<TelescopeEntryTagEntity> EntryTags => Set<TelescopeEntryTagEntity>();
    public DbSet<TelescopeMonitoringEntity> Monitoring => Set<TelescopeMonitoringEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureTelescopeModel(modelBuilder);
    }

    /// <summary>
    /// Configures the Telescope tables on any application <see cref="ModelBuilder"/> so consumer apps can include
    /// Telescope in their own EF Core migrations if desired.
    /// </summary>
    public static void ConfigureTelescopeModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<TelescopeEntryEntity>(entity =>
        {
            entity.ToTable("telescope_entries");
            entity.HasKey(e => e.Sequence);
            entity.Property(e => e.Sequence).HasColumnName("sequence").ValueGeneratedOnAdd();
            entity.Property(e => e.Uuid).HasColumnName("uuid").HasMaxLength(36).IsRequired();
            entity.Property(e => e.BatchId).HasColumnName("batch_id").HasMaxLength(36).IsRequired();
            entity.Property(e => e.FamilyHash).HasColumnName("family_hash").HasMaxLength(255);
            entity.Property(e => e.ShouldDisplayOnIndex).HasColumnName("should_display_on_index").HasDefaultValue(true);
            entity.Property(e => e.Type).HasColumnName("type").HasMaxLength(20).IsRequired();
            entity.Property(e => e.Content).HasColumnName("content").IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");

            entity.HasIndex(e => e.Uuid).IsUnique().HasDatabaseName("telescope_entries_uuid_unique");
            entity.HasIndex(e => e.BatchId).HasDatabaseName("telescope_entries_batch_id_index");
            entity.HasIndex(e => e.FamilyHash).HasDatabaseName("telescope_entries_family_hash_index");
            entity.HasIndex(e => e.CreatedAt).HasDatabaseName("telescope_entries_created_at_index");
            entity.HasIndex(e => new { e.Type, e.ShouldDisplayOnIndex }).HasDatabaseName("telescope_entries_type_should_display_on_index_index");
        });

        modelBuilder.Entity<TelescopeEntryTagEntity>(entity =>
        {
            entity.ToTable("telescope_entries_tags");
            entity.HasKey(e => new { e.EntryUuid, e.Tag });
            entity.Property(e => e.EntryUuid).HasColumnName("entry_uuid").HasMaxLength(36).IsRequired();
            entity.Property(e => e.Tag).HasColumnName("tag").HasMaxLength(255).IsRequired();
            entity.HasIndex(e => e.Tag).HasDatabaseName("telescope_entries_tags_tag_index");

            entity.HasOne(e => e.Entry)
                .WithMany(e => e.Tags)
                .HasForeignKey(e => e.EntryUuid)
                .HasPrincipalKey(e => e.Uuid)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TelescopeMonitoringEntity>(entity =>
        {
            entity.ToTable("telescope_monitoring");
            entity.HasKey(e => e.Tag);
            entity.Property(e => e.Tag).HasColumnName("tag").HasMaxLength(255).IsRequired();
        });
    }
}
