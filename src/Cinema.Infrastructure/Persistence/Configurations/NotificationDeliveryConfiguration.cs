using Cinema.Application.Common.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Infrastructure.Persistence.Configurations;

public sealed class NotificationDeliveryConfiguration : IEntityTypeConfiguration<NotificationDelivery>
{
    public void Configure(EntityTypeBuilder<NotificationDelivery> builder)
    {
        builder.ToTable("notification_deliveries");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Channel).IsRequired().HasMaxLength(32);
        builder.Property(x => x.Type).IsRequired().HasMaxLength(64);
        builder.Property(x => x.PayloadJson).IsRequired();
        builder.Property(x => x.Status).HasConversion<int>().IsConcurrencyToken();
        builder.Property(x => x.OwnerVersion).IsConcurrencyToken();
        builder.Property(x => x.LastError).HasMaxLength(512);

        // D7: stable deduplication per logical notificationId and channel.
        builder.HasIndex(x => new { x.NotificationId, x.Channel }).IsUnique();
        builder.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
        builder.HasIndex(x => x.UserId);
    }
}
