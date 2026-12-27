using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Converters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Orders.Infrastructure.Persistence.Configurations;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("orders", table => table.HasCheckConstraint("order_paid_currency", "paid_currency IS NULL OR (paid_currency ~ '^[A-Z]{3}$' AND paid_amount > 0 AND paid_at IS NOT NULL AND payment_transaction_id IS NOT NULL)"));
        builder.Property(x => x.PaidCurrency).HasMaxLength(3);
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasConversion(x => x.Value, x => new EntityId<Order>(x));

        builder.Property(x => x.TotalAmount)
            .IsRequired()
            .HasPrecision(18, 2);

        builder.Property(x => x.PaidAmount)
            .IsRequired()
            .HasPrecision(18, 2);

        builder.Property(x => x.BookingDate)
            .HasConversion(new DateTimeUtcConverter());

        builder.Property(x => x.PaidAt)
            .HasColumnType("timestamp with time zone");

        builder.Property(x => x.Status)
            .HasConversion<int>();
        builder.Property(x => x.CheckoutVersion).IsConcurrencyToken();

        builder.Property(x => x.PaymentTransactionId)
            .HasMaxLength(255);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.SessionId)
            .HasConversion(x => x.Value, x => new EntityId<Session>(x));

        builder.HasOne(x => x.Session)
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Property(o => o.GoldOriginalTicketPrice).HasPrecision(18, 2);
        builder.Property(o => o.GoldOriginalTotal).HasPrecision(18, 2);
        builder.Property(o => o.GoldOriginalPaid).HasPrecision(18, 2);
        builder.HasIndex(o => new { o.GoldCheckoutState, o.GoldRecoveryAfter });
        builder.HasIndex(o => new { o.Status, o.BookingDate });
        builder.HasIndex(o => o.UserId);
    }
}
