using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Scheduling.Infrastructure.Persistence.Configurations;

public class UserCinemaAssignmentConfiguration : IEntityTypeConfiguration<UserCinemaAssignment>
{
    public void Configure(EntityTypeBuilder<UserCinemaAssignment> builder)
    {
        builder.ToTable("user_cinema_assignments");

        builder.HasKey(x => new { x.UserId, x.CinemaId });

        builder.Property(x => x.CinemaId)
            .HasConversion(x => x.Value, x => new EntityId<CinemaVenue>(x));

        builder.HasOne(x => x.Cinema)
            .WithMany()
            .HasForeignKey(x => x.CinemaId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(x => x.AssignedAtUtc)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());
    }
}
