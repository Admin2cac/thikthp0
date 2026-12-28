using Microsoft.EntityFrameworkCore;

namespace BulkNotification.Shared;

public class NotificationDbContext(DbContextOptions<NotificationDbContext> options) : DbContext(options)
{
    public DbSet<Recipient> Recipients => Set<Recipient>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Recipient>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.FullName).HasMaxLength(150).IsRequired();
            entity.Property(r => r.Email).HasMaxLength(200).IsRequired();
            entity.Property(r => r.PhoneNumber).HasMaxLength(30);
        });

        modelBuilder.Entity<Campaign>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Title).HasMaxLength(200).IsRequired();
            entity.Property(c => c.Message).HasMaxLength(2000).IsRequired();
            entity.Property(c => c.Channel).HasMaxLength(20).IsRequired();
            entity.Property(c => c.Status).HasMaxLength(30).IsRequired();

            entity.HasMany(c => c.Deliveries)
                .WithOne(d => d.Campaign)
                .HasForeignKey(d => d.CampaignId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Delivery>(entity =>
        {
            entity.HasKey(d => d.Id);
            entity.Property(d => d.RecipientName).HasMaxLength(150).IsRequired();
            entity.Property(d => d.RecipientAddress).HasMaxLength(200).IsRequired();
            entity.Property(d => d.Channel).HasMaxLength(20).IsRequired();
            entity.Property(d => d.Status).HasMaxLength(20).IsRequired();
            entity.Property(d => d.LastError).HasMaxLength(500);
            entity.Property(d => d.ProcessedBy).HasMaxLength(100);
            entity.Property(d => d.CorrelationId).HasMaxLength(100);

            entity.HasIndex(d => new { d.CampaignId, d.Status });
        });

        modelBuilder.Entity<IdempotencyRecord>(entity =>
        {
            entity.HasKey(r => r.Key);
            entity.Property(r => r.Key).HasMaxLength(128).IsRequired();
            entity.Property(r => r.RequestHash).HasMaxLength(64).IsRequired();
            entity.HasOne<Campaign>()
                .WithMany()
                .HasForeignKey(r => r.CampaignId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => r.CampaignId);
        });
    }
}
