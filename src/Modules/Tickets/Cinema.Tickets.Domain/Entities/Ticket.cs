using Cinema.Domain.Common;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions; 

namespace Cinema.Domain.Entities;

public class Ticket
{
    public EntityId<Ticket> Id { get; }
    public decimal PriceSnapshot { get; private set; }
    public TicketStatus TicketStatus { get; private set; }

    public EntityId<Order> OrderId { get; private set; }

    public EntityId<Session> SessionId { get; private set; }
    public Session? Session { get; private set; }

    public EntityId<Seat> SeatId { get; private set; }
    public Seat? Seat { get; private set; }
    public string? SeatClassSnapshot { get; private set; }

    // S4 tariff breakdown snapshots frozen at reservation time (D3 nullable for legacy tickets).
    public decimal? BasePriceSnapshot { get; private set; }
    public decimal? FormatSurchargeSnapshot { get; private set; }
    public decimal? EventSurchargeSnapshot { get; private set; }
    public decimal? StandardPriceSnapshot { get; private set; }
    public int? PricingVersionSnapshot { get; private set; }

    // S5.1 entry evidence preserved across cinema-initiated incident refunds (D3 additive).
    public DateTime? UsedAtUtc { get; private set; }
    public bool WasUsedBeforeRefund { get; private set; }
    
    private Ticket(EntityId<Ticket> id,
        decimal priceSnapshot,
        TicketStatus ticketStatus,
        EntityId<Order> orderId,
        EntityId<Session> sessionId,
        EntityId<Seat> seatId,
        string? seatClassSnapshot = null)
    {
        Id = id;
        PriceSnapshot = priceSnapshot;
        TicketStatus = ticketStatus;
        OrderId = orderId;
        SessionId = sessionId;
        SeatId = seatId;
        SeatClassSnapshot = seatClassSnapshot;
    }

    public static Ticket New(
        EntityId<Ticket> id,
        decimal priceSnapshot,
        TicketStatus ticketStatus,
        EntityId<Order> orderId,
        EntityId<Session> sessionId,
        EntityId<Seat> seatId,
        string? seatClassSnapshot = null) => new(id, priceSnapshot, ticketStatus, orderId, sessionId, seatId, seatClassSnapshot);

    public static Ticket Reserve(
        EntityId<Ticket> id,
        decimal priceSnapshot,
        EntityId<Order> orderId,
        EntityId<Session> sessionId,
        EntityId<Seat> seatId,
        string? seatClassSnapshot = null) => new(id, priceSnapshot, TicketStatus.Reserved, orderId, sessionId, seatId, seatClassSnapshot);

    public void ConfirmPurchase(Order order)
    {
        if (order.Id != OrderId || order.SessionId != SessionId || order.Status != OrderStatus.Paid)
            throw new DomainException("Ticket purchase requires confirmation of its owning order.");
        if (TicketStatus == TicketStatus.Valid)
            return;
        if (TicketStatus != TicketStatus.Reserved)
            throw new DomainException($"Cannot confirm a ticket in {TicketStatus} status.");
        TicketStatus = TicketStatus.Valid;
    }

    public void ReleaseReservation(Order order)
    {
        if (order.Id != OrderId || order.SessionId != SessionId ||
            order.Status is not (OrderStatus.Failed or OrderStatus.Expired or OrderStatus.Cancelled))
            throw new DomainException("Ticket release requires a terminal owning order.");
        if (TicketStatus == TicketStatus.Released)
            return;
        if (TicketStatus != TicketStatus.Reserved)
            throw new DomainException($"Cannot release a ticket in {TicketStatus} status.");
        TicketStatus = TicketStatus.Released;
    }
    

    public void MarkAsRefunded()
    {
        if (TicketStatus == TicketStatus.Refunded)
            return;
        if (TicketStatus != TicketStatus.Valid)
            throw new DomainException($"Cannot refund a ticket in {TicketStatus} status.");
            
        TicketStatus = TicketStatus.Refunded;
    }

    /// <summary>
    /// S5.1: Cinema-initiated cancellation / emergency interruption refund.
    /// Allows refunding Valid or Used tickets while preserving entry evidence without ever reverting Used to Valid.
    /// </summary>
    public void MarkAsRefundedForSessionIncident()
    {
        if (TicketStatus == TicketStatus.Refunded)
            return;
        if (TicketStatus == TicketStatus.Used)
        {
            WasUsedBeforeRefund = true;
            UsedAtUtc ??= DateTime.UtcNow;
            TicketStatus = TicketStatus.Refunded;
            return;
        }
        if (TicketStatus != TicketStatus.Valid)
            throw new DomainException($"Cannot refund a ticket in {TicketStatus} status during session incident.");

        TicketStatus = TicketStatus.Refunded;
    }

    public void MarkAsUsed() => MarkAsUsed(null);

    public void MarkAsUsed(DateTime? usedAtUtc)
    {
        if (TicketStatus != TicketStatus.Valid)
            throw new DomainException($"Cannot use ticket. Current status: {TicketStatus}");
            
        TicketStatus = TicketStatus.Used;
        UsedAtUtc ??= usedAtUtc ?? DateTime.UtcNow;
    }

    public bool IsGoldUpgraded { get; private set; }

    public void RestoreGoldUpgrade(decimal originalPrice)
    {
        PriceSnapshot = originalPrice;
        IsGoldUpgraded = false;
    }

    public void ApplyGoldUpgrade(decimal standardPrice)
    {
        if (TicketStatus is not (TicketStatus.Reserved or TicketStatus.Valid))
            throw new DomainException($"Cannot upgrade a ticket in {TicketStatus} status.");
        if (IsGoldUpgraded)
            throw new DomainException("Ticket is already gold upgraded.");

        PriceSnapshot = standardPrice;
        IsGoldUpgraded = true;
    }

    public void SetPricingBreakdown(
        decimal basePrice,
        decimal formatSurcharge,
        decimal eventSurcharge,
        decimal? standardPrice,
        int pricingVersion)
    {
        BasePriceSnapshot = decimal.Round(basePrice, 2, MidpointRounding.AwayFromZero);
        FormatSurchargeSnapshot = decimal.Round(formatSurcharge, 2, MidpointRounding.AwayFromZero);
        EventSurchargeSnapshot = decimal.Round(eventSurcharge, 2, MidpointRounding.AwayFromZero);
        StandardPriceSnapshot = standardPrice.HasValue
            ? decimal.Round(standardPrice.Value, 2, MidpointRounding.AwayFromZero)
            : null;
        PricingVersionSnapshot = pricingVersion;
    }
}
