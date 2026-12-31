using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Orders.Infrastructure.Persistence.Configurations;

public sealed class ReservationReceiptConfiguration : IEntityTypeConfiguration<ReservationReceipt>
{
    public void Configure(EntityTypeBuilder<ReservationReceipt> builder)
    {
        builder.ToTable("reservation_receipts");
        builder.HasKey(x => new { x.UserId, x.RequestId });
        builder.Property(x => x.RequestId).HasMaxLength(128);
        builder.Property(x => x.Status).HasMaxLength(32);
        builder.Property(x => x.TotalAmount).HasPrecision(18, 2);
        builder.Property(x => x.OrderId).HasConversion(id => id.Value, id => new EntityId<Order>(id));
        builder.HasOne<Order>().WithOne().HasForeignKey<ReservationReceipt>(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}
