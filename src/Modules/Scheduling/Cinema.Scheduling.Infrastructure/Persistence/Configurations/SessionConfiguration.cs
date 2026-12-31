using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Scheduling.Infrastructure.Persistence.Configurations;

public class SessionConfiguration : IEntityTypeConfiguration<Session>
{
    public void Configure(EntityTypeBuilder<Session> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasConversion(x => x.Value, x => new EntityId<Session>(x));

        builder.Property(x => x.StartTime)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.EndTime)
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.OccupancyEndTime)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.PreShowMinutes);
        builder.Property(x => x.CleaningMinutes);
        builder.Property(x => x.MovieDurationMinutes);
        builder.Property(x => x.SalesOpenAt)
            .HasConversion(new DateTimeUtcConverter());

        builder.ToTable(table => table.HasCheckConstraint("session_screening_end_valid",
            "end_time IS NULL OR (end_time > start_time AND end_time <= occupancy_end_time)"));

        builder.Property(x => x.Status)
            .HasConversion<int>();
        
        builder.Property(x => x.IsLoyaltyPaymentAllowed)
            .IsRequired()
            .HasDefaultValue(true);

        builder.Property(x => x.EventType)
            .IsRequired()
            .HasMaxLength(50)
            .HasDefaultValue("STANDARD");
        
        builder.Property(x => x.HallId)
            .HasConversion(x => x.Value, x => new EntityId<Hall>(x));

        builder.HasOne(x => x.Hall)
            .WithMany(x => x.Sessions)
            .HasForeignKey(x => x.HallId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.MovieId)
            .HasConversion(x => x.Value, x => new EntityId<Movie>(x));
        
        builder.HasOne(x => x.Movie)
            .WithMany()
            .HasForeignKey(x => x.MovieId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(x => x.PricingId)
            .HasConversion(x => x.Value, x => new EntityId<Pricing>(x));

        builder.HasOne(x => x.Pricing)
            .WithMany()
            .HasForeignKey(x => x.PricingId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.FormatTechnologyId)
            .HasConversion(
                x => x.HasValue ? x.Value.Value : (Guid?)null,
                x => x.HasValue ? new EntityId<Technology>(x.Value) : null);
        builder.HasOne(x => x.FormatTechnology)
            .WithMany()
            .HasForeignKey(x => x.FormatTechnologyId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.AudioLanguageId)
            .HasConversion(
                x => x.HasValue ? x.Value.Value : (Guid?)null,
                x => x.HasValue ? new EntityId<Language>(x.Value) : null);
        builder.HasOne(x => x.AudioLanguage)
            .WithMany()
            .HasForeignKey(x => x.AudioLanguageId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.SubtitleLanguageId)
            .HasConversion(
                x => x.HasValue ? x.Value.Value : (Guid?)null,
                x => x.HasValue ? new EntityId<Language>(x.Value) : null);
        builder.HasOne(x => x.SubtitleLanguage)
            .WithMany()
            .HasForeignKey(x => x.SubtitleLanguageId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(s => new { s.EndTime, s.Id })
            .HasFilter("end_time IS NOT NULL AND status IN (0,1,2,5)");
        builder.HasQueryFilter(s => s.Hall!.IsActive);
        builder.HasIndex(s => new { s.HallId, s.StartTime, s.OccupancyEndTime })
            .HasDatabaseName("IX_Sessions_Hall_Time_Overlap");
    }
}
