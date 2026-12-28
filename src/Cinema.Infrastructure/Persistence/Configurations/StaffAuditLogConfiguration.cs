using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Infrastructure.Persistence.Configurations;

public class StaffAuditLogConfiguration : IEntityTypeConfiguration<StaffAuditLog>
{
    public void Configure(EntityTypeBuilder<StaffAuditLog> builder)
    {
        builder.ToTable("staff_audit_logs");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Action)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(x => x.TargetEntityType)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(x => x.TargetEntityId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.DetailsJson)
            .IsRequired(false);

        builder.Property(x => x.OccurredAtUtc)
            .IsRequired()
            .HasConversion(new DateTimeUtcConverter());

        builder.HasIndex(x => new { x.TargetEntityType, x.TargetEntityId, x.OccurredAtUtc });
        builder.HasIndex(x => new { x.ActorUserId, x.OccurredAtUtc });
    }
}
