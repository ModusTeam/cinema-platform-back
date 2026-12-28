using Cinema.Domain.Common;

namespace Cinema.Domain.Entities;

public sealed class CheckoutQuote
{
    public const string CurrentPolicyVersion = "v1";

    private CheckoutQuote() { }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public EntityId<Order>? OrderId { get; private set; }
    public EntityId<Session> SessionId { get; private set; }
    public List<Guid> SeatIds { get; private set; } = [];
    public bool ApplyGoldUpgrade { get; private set; }
    public bool UseLoyaltyPoints { get; private set; }
    public int? RequestedLoyaltyPoints { get; private set; }
    public string PolicyVersion { get; private set; } = CurrentPolicyVersion;
    public string Currency { get; private set; } = "UAH";
    public decimal OriginalAmount { get; private set; }
    public decimal GoldDiscountAmount { get; private set; }
    public Guid? GoldSeatId { get; private set; }
    public decimal AmountAfterGoldUpgrade { get; private set; }
    public int PointsToDeduct { get; private set; }
    public decimal PointsDiscountAmount { get; private set; }
    public decimal FinalAmountToPay { get; private set; }
    public bool CanCheckout { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    public static CheckoutQuote Create(
        Guid userId,
        EntityId<Order>? orderId,
        EntityId<Session> sessionId,
        IEnumerable<Guid> seatIds,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        string currency,
        decimal originalAmount,
        decimal goldDiscountAmount,
        Guid? goldSeatId,
        decimal amountAfterGoldUpgrade,
        int pointsToDeduct,
        decimal pointsDiscountAmount,
        decimal finalAmountToPay,
        bool canCheckout,
        DateTime expiresAtUtc,
        string policyVersion = CurrentPolicyVersion,
        int? requestedLoyaltyPoints = null)
    {
        return new CheckoutQuote
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            OrderId = orderId,
            SessionId = sessionId,
            SeatIds = seatIds.Distinct().Order().ToList(),
            ApplyGoldUpgrade = applyGoldUpgrade,
            UseLoyaltyPoints = useLoyaltyPoints,
            RequestedLoyaltyPoints = requestedLoyaltyPoints,
            PolicyVersion = policyVersion,
            Currency = currency,
            OriginalAmount = originalAmount,
            GoldDiscountAmount = goldDiscountAmount,
            GoldSeatId = goldSeatId,
            AmountAfterGoldUpgrade = amountAfterGoldUpgrade,
            PointsToDeduct = pointsToDeduct,
            PointsDiscountAmount = pointsDiscountAmount,
            FinalAmountToPay = finalAmountToPay,
            CanCheckout = canCheckout,
            ExpiresAtUtc = expiresAtUtc,
            CreatedAtUtc = DateTime.UtcNow
        };
    }
}
