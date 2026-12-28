using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Scheduling.Infrastructure.Persistence.Configurations;

public class CinemaVenueConfiguration : IEntityTypeConfiguration<CinemaVenue>
{
    public void Configure(EntityTypeBuilder<CinemaVenue> builder)
    {
        builder.ToTable("cinemas");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id)
            .HasConversion(x => x.Value, x => new EntityId<CinemaVenue>(x));

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(150);

        builder.Property(x => x.City)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(x => x.Address)
            .IsRequired()
            .HasMaxLength(300);

        builder.Property(x => x.TimeZone)
            .IsRequired()
            .HasMaxLength(64)
            .HasDefaultValue("Europe/Kyiv");

        builder.Property(x => x.IsActive)
            .IsRequired()
            .HasDefaultValue(true);

        builder.HasIndex(x => new { x.Name, x.City })
            .IsUnique()
            .HasFilter("is_active = true");
    }
}
