using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Scheduling.Infrastructure.Persistence.Configurations;

public class HallConfiguration : IEntityTypeConfiguration<Hall>
{
    public void Configure(EntityTypeBuilder<Hall> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id)
            .HasConversion(x => x.Value, x => new EntityId<Hall>(x));
        
        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(x => x.CinemaId)
            .HasConversion(
                x => x.HasValue ? x.Value.Value : (Guid?)null,
                x => x.HasValue ? new EntityId<CinemaVenue>(x.Value) : null);

        builder.HasOne(x => x.Cinema)
            .WithMany(c => c.Halls)
            .HasForeignKey(x => x.CinemaId)
            .OnDelete(DeleteBehavior.Restrict);

        // S3 #7: hall name is unique within a cinema; legacy unattached halls remain unique by active name.
        builder.HasIndex(x => new { x.CinemaId, x.Name })
            .IsUnique()
            .HasFilter("cinema_id IS NOT NULL AND is_active = true")
            .HasDatabaseName("ix_halls_cinema_id_name");

        builder.HasIndex(x => x.Name)
            .IsUnique()
            .HasFilter("cinema_id IS NULL AND is_active = true")
            .HasDatabaseName("ix_halls_name_legacy");

        builder.Property(x => x.PhysicalCapacity)
            .IsRequired()
            .HasDefaultValue(0);
        
        builder.Property(x => x.TotalCapacity)
            .IsRequired();

        builder.Property(x => x.IsActive)
            .HasDefaultValue(true)
            .IsRequired();
        
        builder.HasQueryFilter(h => h.IsActive);
        
        builder.Metadata.FindNavigation(nameof(Hall.Seats))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);

        builder.Metadata.FindNavigation(nameof(Hall.Technologies))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);
        
        builder.HasMany(h => h.Seats)
            .WithOne(s => s.Hall)
            .HasForeignKey(s => s.HallId)
            .OnDelete(DeleteBehavior.Cascade);
        
        builder.HasMany(h => h.Technologies)
            .WithOne(ht => ht.Hall)
            .HasForeignKey(ht => ht.HallId)
            .OnDelete(DeleteBehavior.Cascade);
        
        builder.HasMany(h => h.Sessions)
            .WithOne(s => s.Hall)
            .HasForeignKey(s => s.HallId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}