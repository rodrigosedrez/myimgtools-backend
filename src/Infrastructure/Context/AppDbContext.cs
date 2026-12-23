using Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Context;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<PlatformPreset> PlatformPresets => Set<PlatformPreset>();
    public DbSet<ImageProcessingJob> ImageProcessingJobs => Set<ImageProcessingJob>();
    public DbSet<ProcessedImage> ProcessedImages => Set<ProcessedImage>();
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<CreditTransaction> CreditTransactions => Set<CreditTransaction>();
    public DbSet<UserLibraryItem> UserLibraryItems => Set<UserLibraryItem>();
    public DbSet<FlyerTemplate> FlyerTemplates => Set<FlyerTemplate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MediaAsset>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.OriginalFileName)
                .IsRequired()
                .HasMaxLength(260);

            entity.Property(x => x.StorageKey)
                .IsRequired()
                .HasMaxLength(500);

            entity.Property(x => x.ContentType)
                .IsRequired()
                .HasMaxLength(120);

            entity.OwnsOne(x => x.Dimensions, d =>
            {
                d.Property(p => p.Width);
                d.Property(p => p.Height);
                d.Ignore(p => p.AspectRatio);
            });

            entity.HasMany(x => x.ProcessedImages)
                .WithOne()
                .HasForeignKey(p => p.MediaAssetId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.ProcessedImages)
                .UsePropertyAccessMode(PropertyAccessMode.Field);

            entity.HasIndex(x => x.OwnerId);
        });

        modelBuilder.Entity<PlatformPreset>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Name)
                .IsRequired()
                .HasMaxLength(150);

            entity.Property(x => x.PortalName)
                .IsRequired()
                .HasMaxLength(150);

            entity.Property(x => x.PortalUrl)
                .HasMaxLength(500);

            entity.Property(x => x.BackgroundColorHex)
                .HasMaxLength(16);

            entity.Property(x => x.FormattingDescription)
                .HasMaxLength(1000);

            entity.Property(x => x.SourceUrl)
                .HasMaxLength(500);

            entity.OwnsOne(x => x.TargetDimensions, d =>
            {
                d.Property(p => p.Width);
                d.Property(p => p.Height);
                d.Ignore(p => p.AspectRatio);
            });

            entity.HasIndex(x => x.Platform);
            entity.HasIndex(x => x.PortalName);
            entity.HasIndex(x => x.ImageType);
            entity.HasIndex(x => x.OwnerId);
        });

        modelBuilder.Entity<ImageProcessingJob>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.ErrorMessage)
                .HasMaxLength(2000);

            entity.Property(x => x.TargetPortalName)
                .HasMaxLength(150);

            entity.PrimitiveCollection(x => x.TargetPresetIds)
                .HasField("_targetPresetIds")
                .UsePropertyAccessMode(PropertyAccessMode.Field);

            entity.PrimitiveCollection(x => x.TargetImageTypes)
                .HasField("_targetImageTypes")
                .UsePropertyAccessMode(PropertyAccessMode.Field);

            entity.OwnsOne(x => x.CustomCropArea, c =>
            {
                c.Property(p => p.X);
                c.Property(p => p.Y);
                c.Property(p => p.Width);
                c.Property(p => p.Height);
            });

            entity.HasOne(x => x.MediaAsset)
                .WithMany()
                .HasForeignKey(x => x.MediaAssetId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(x => x.Results)
                .WithOne()
                .HasForeignKey(p => p.ProcessingJobId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Results)
                .UsePropertyAccessMode(PropertyAccessMode.Field);

            entity.HasIndex(x => x.OwnerId);
            entity.HasIndex(x => x.MediaAssetId);
        });

        modelBuilder.Entity<ProcessedImage>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.FileName)
                .IsRequired()
                .HasMaxLength(260);

            entity.Property(x => x.StorageKey)
                .IsRequired()
                .HasMaxLength(500);

            entity.Property(x => x.ThumbnailStorageKey)
                .HasMaxLength(500);

            entity.Property(x => x.ZipArchiveStorageKey)
                .HasMaxLength(500);

            entity.OwnsOne(x => x.Dimensions, d =>
            {
                d.Property(p => p.Width);
                d.Property(p => p.Height);
                d.Ignore(p => p.AspectRatio);
            });

            entity.HasIndex(x => x.MediaAssetId);
            entity.HasIndex(x => x.ProcessingJobId);
            entity.HasIndex(x => x.PlatformPresetId);
        });

        modelBuilder.Entity<UserAccount>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Username)
                .IsRequired()
                .HasMaxLength(80);

            entity.Property(x => x.Email)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.PasswordHash)
                .IsRequired()
                .HasMaxLength(300);

            entity.Property(x => x.Role)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(x => x.AdminKeyHash)
                .HasMaxLength(300);

            entity.Property(x => x.AllowedScopes)
                .IsRequired()
                .HasMaxLength(500);

            entity.Property(x => x.PreferredTheme)
                .IsRequired()
                .HasMaxLength(16);

            entity.Property(x => x.PreferredLocale)
                .IsRequired()
                .HasMaxLength(16);

            entity.Property(x => x.CreditRegionLocale)
                .HasMaxLength(16);

            entity.Property(x => x.GoogleEmail)
                .HasMaxLength(200);

            entity.Property(x => x.FacebookEmail)
                .HasMaxLength(200);

            entity.HasIndex(x => x.Username).IsUnique();
            entity.HasIndex(x => x.Email).IsUnique();
            entity.HasIndex(x => x.GoogleEmail);
            entity.HasIndex(x => x.FacebookEmail);
            entity.HasIndex(x => x.IsAdmin);
        });

        modelBuilder.Entity<CreditTransaction>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Reason)
                .IsRequired()
                .HasMaxLength(300);

            entity.Property(x => x.ExternalReference)
                .HasMaxLength(150);

            entity.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => x.UserAccountId);
            entity.HasIndex(x => x.CreatedAtUtc);
            entity.HasIndex(x => x.ExternalReference)
                .IsUnique()
                .HasFilter("\"ExternalReference\" IS NOT NULL");
        });

        modelBuilder.Entity<UserLibraryItem>(entity =>
        {
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Category).IsRequired().HasMaxLength(64);
            entity.Property(x => x.FolderName).IsRequired().HasMaxLength(120);
            entity.Property(x => x.SubFolder).IsRequired().HasMaxLength(150);
            entity.Property(x => x.Title).IsRequired().HasMaxLength(260);
            entity.Property(x => x.OperationType).IsRequired().HasMaxLength(80);
            entity.Property(x => x.ChangeDetails).IsRequired().HasMaxLength(1000);
            entity.Property(x => x.SourceService).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ThumbnailStorageKey).IsRequired().HasMaxLength(600);
            entity.Property(x => x.AssetStorageKey).IsRequired().HasMaxLength(600);
            entity.Property(x => x.AssetFileName).IsRequired().HasMaxLength(260);
            entity.Property(x => x.AssetContentType).IsRequired().HasMaxLength(120);
            entity.Property(x => x.OwnerHash).IsRequired().HasMaxLength(128);
            entity.Property(x => x.ContentHash).IsRequired().HasMaxLength(128);

            entity.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => x.UserAccountId);
            entity.HasIndex(x => x.Category);
            entity.HasIndex(x => x.CreatedAtUtc);
            entity.HasIndex(x => x.ExpiresAtUtc);
            entity.HasIndex(x => new { x.UserAccountId, x.ContentHash });
        });

        modelBuilder.Entity<FlyerTemplate>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Category).IsRequired().HasMaxLength(80);
            entity.Property(x => x.PrimaryColorHex).IsRequired().HasMaxLength(24);
            entity.Property(x => x.SecondaryColorHex).IsRequired().HasMaxLength(24);
            entity.Property(x => x.BackgroundStyle).HasMaxLength(400);
            entity.Property(x => x.SanitizedLayoutJson).IsRequired();
            entity.Property(x => x.LayoutSignatureHash).IsRequired().HasMaxLength(128);

            entity.HasIndex(x => x.Category);
            entity.HasIndex(x => x.LayoutSignatureHash).IsUnique();
            entity.HasIndex(x => x.CreatedAtUtc);
        });
    }
}
