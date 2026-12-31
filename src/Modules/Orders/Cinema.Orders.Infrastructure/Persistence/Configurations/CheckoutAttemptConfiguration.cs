using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Orders.Infrastructure.Persistence.Configurations;

public sealed class CheckoutAttemptConfiguration : IEntityTypeConfiguration<CheckoutAttempt>
{
    public void Configure(EntityTypeBuilder<CheckoutAttempt> builder)
    {
        builder.ToTable("checkout_attempts");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.OrderId).HasConversion(id => id.Value, id => new EntityId<Order>(id));
        builder.HasOne<Order>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(x => x.ReservedTotal).HasPrecision(18, 2);
        builder.Property(x => x.OwnerVersion).IsConcurrencyToken();
        builder.Property(x => x.ClosedAt).IsConcurrencyToken();
        builder.Property(x => x.IdempotencyKey).HasMaxLength(128);
        builder.Property(x => x.FailureCode).HasMaxLength(64);
        builder.Property(x => x.DebitKey).HasMaxLength(128);
        builder.Property(x => x.RefundKey).HasMaxLength(128);
        builder.Property(x => x.AmountToPay).HasPrecision(18, 2);
        builder.Property(x => x.ChargeCurrency).HasMaxLength(8);
        builder.Property(x => x.LastCompensationError).HasMaxLength(500);
        builder.Property(x => x.PolicyVersion).HasMaxLength(32).IsRequired();
        builder.Property(x => x.PaymentKey).HasMaxLength(128);
        builder.Property(x => x.ProviderPaymentId).HasMaxLength(128);
        builder.Property(x => x.TechnicalRefundKey).HasMaxLength(128);
        builder.Property(x => x.ProviderRefundId).HasMaxLength(128);
        builder.HasIndex(x => new { x.DebitState, x.NextRecoveryAtUtc }).HasFilter("closed_at IS NULL");
        builder.HasIndex(x => x.OrderId).IsUnique().HasFilter("closed_at IS NULL");
        builder.HasIndex(x => new { x.UserId, x.IdempotencyKey }).IsUnique()
            .HasFilter("idempotency_key IS NOT NULL");
    }
}
