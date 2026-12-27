using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Orders.Infrastructure.Persistence.Configurations;

public sealed class CheckoutQuoteConfiguration : IEntityTypeConfiguration<CheckoutQuote>
{
    public void Configure(EntityTypeBuilder<CheckoutQuote> builder)
    {
        builder.ToTable("checkout_quotes");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.OrderId).HasConversion(
            id => id.HasValue ? id.Value.Value : (Guid?)null,
            id => id.HasValue ? new EntityId<Order>(id.Value) : null);
        builder.Property(x => x.SessionId).HasConversion(id => id.Value, id => new EntityId<Session>(id));
        builder.Property(x => x.PolicyVersion).HasMaxLength(32).IsRequired();
        builder.Property(x => x.Currency).HasMaxLength(8).IsRequired();
        builder.Property(x => x.OriginalAmount).HasPrecision(18, 2);
        builder.Property(x => x.GoldDiscountAmount).HasPrecision(18, 2);
        builder.Property(x => x.AmountAfterGoldUpgrade).HasPrecision(18, 2);
        builder.Property(x => x.PointsDiscountAmount).HasPrecision(18, 2);
        builder.Property(x => x.FinalAmountToPay).HasPrecision(18, 2);
        builder.HasIndex(x => new { x.UserId, x.CreatedAtUtc });
    }
}
