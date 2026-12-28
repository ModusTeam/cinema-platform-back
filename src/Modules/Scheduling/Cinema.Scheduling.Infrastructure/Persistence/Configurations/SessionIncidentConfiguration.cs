using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Scheduling.Infrastructure.Persistence.Configurations;

public sealed class SessionIncidentConfiguration : IEntityTypeConfiguration<SessionIncident>
{
    public void Configure(EntityTypeBuilder<SessionIncident> builder)
    {
        builder.ToTable("session_incidents");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.SessionId)
            .HasConversion(x => x.Value, x => new EntityId<Session>(x))
            .IsRequired();

        builder.Property(x => x.IncidentType)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.Reason)
            .IsRequired()
            .HasMaxLength(500);

        builder.Property(x => x.Resolution)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.OccurredAtUtc)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.OriginalEndTimeUtc)
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.OriginalOccupancyEndTimeUtc)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.ResolvedAtUtc)
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.ResumedEndTimeUtc)
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.ResumedOccupancyEndTimeUtc)
            .HasConversion(new DateTimeUtcConverter());

        builder.HasOne<Session>()
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.SessionId, x.OccurredAtUtc });
        builder.HasIndex(x => x.Resolution);
    }
}
