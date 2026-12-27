using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public enum CheckoutDebitState
{
    None = 0,
    Pending = 1,
    Applied = 2,
    Unknown = 3,
    Rejected = 4,
    ClosedWithoutDebit = 5,
    RefundPending = 6,
    Refunded = 7,
    ReconciliationRequired = 8
}

public sealed class CheckoutAttempt
{
    private CheckoutAttempt() { }

    public Guid Id { get; private set; }
    public EntityId<Order> OrderId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid SessionId { get; private set; }
    public decimal ReservedTotal { get; private set; }
    public bool ApplyGoldUpgrade { get; private set; }
    public bool UseLoyaltyPoints { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public Guid? QuoteId { get; private set; }
    public string? FailureCode { get; private set; }
    public int? DebitPoints { get; private set; }
    public string? DebitKey { get; private set; }
    public CheckoutDebitState DebitState { get; private set; }
    public string? RefundKey { get; private set; }
    public decimal? AmountToPay { get; private set; }
    public string? ChargeCurrency { get; private set; }
    public long OwnerVersion { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? ClosedAt { get; private set; }

    public static CheckoutAttempt Start(Order order, bool gold, bool points, string? idempotencyKey = null, Guid? quoteId = null)
    {
        order.StartPayment();
        return new CheckoutAttempt
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            UserId = order.UserId,
            SessionId = order.SessionId.Value,
            ReservedTotal = order.TotalAmount,
            ApplyGoldUpgrade = gold,
            UseLoyaltyPoints = points,
            IdempotencyKey = idempotencyKey,
            QuoteId = quoteId,
            DebitState = CheckoutDebitState.None,
            OwnerVersion = order.CheckoutVersion,
            CreatedAt = DateTime.UtcNow
        };
    }

    public void BeginDebit(Order order, int points, string debitKey, decimal amountToPay, string currency)
    {
        VerifyOwner(order);
        if (DebitState is CheckoutDebitState.Refunded or CheckoutDebitState.ClosedWithoutDebit)
            throw new DomainException("Cannot start debit for a refunded or closed checkout attempt.");
        DebitPoints = points;
        DebitKey = debitKey;
        AmountToPay = amountToPay;
        ChargeCurrency = currency;
        DebitState = CheckoutDebitState.Pending;
    }

    public void ConfirmDebitApplied(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.Applied;
    }

    public void MarkDebitUnknown(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.Unknown;
    }

    public void MarkDebitRejected(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.Rejected;
    }

    public void MarkDebitClosedWithoutDebit(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.ClosedWithoutDebit;
    }

    public void BeginDebitRefund(Order order, string refundKey)
    {
        VerifyOwner(order);
        RefundKey = refundKey;
        DebitState = CheckoutDebitState.RefundPending;
    }

    public void ConfirmDebitRefunded(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.Refunded;
    }

    public void MarkDebitReconciliationRequired(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.ReconciliationRequired;
    }

    public void TakeOver(Order order)
    {
        VerifyOwner(order);
        OwnerVersion = order.RenewCheckoutOwnership();
    }

    public void Close(Order order, string? failureCode = null)
    {
        VerifyOwner(order);
        FailureCode = failureCode;
        ClosedAt = DateTime.UtcNow;
    }

    private void VerifyOwner(Order order)
    {
        if (ClosedAt is not null || order.Id != OrderId || order.CheckoutVersion != OwnerVersion)
            throw new DomainException("Checkout attempt ownership has changed.");
    }
}
