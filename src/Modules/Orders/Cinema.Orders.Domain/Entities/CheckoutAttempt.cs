using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;
using Cinema.Orders.Domain.Policies;

namespace Cinema.Domain.Entities;

public enum CheckoutPaymentState
{
    None = 0,
    Dispatched = 1,
    Succeeded = 2,
    Declined = 3,
    Unknown = 4,
    TechnicalRefundPending = 5,
    TechnicalRefunded = 6,
    ReconciliationRequired = 7
}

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
    public const int MaxCompensationAttempts = 5;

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
    public string? FailureDescription { get; private set; }
    public string? FailurePreviewJson { get; private set; }
    public int? DebitPoints { get; private set; }
    public string? DebitKey { get; private set; }
    public CheckoutDebitState DebitState { get; private set; }
    public string? RefundKey { get; private set; }
    public decimal? AmountToPay { get; private set; }
    public string? ChargeCurrency { get; private set; }
    public int PaymentRecoveryAttempts { get; private set; }
    public int CompensationAttempts { get; private set; }
    public DateTime? NextRecoveryAtUtc { get; private set; }
    public string? LastCompensationError { get; private set; }
    public int GraceMinutes { get; private set; } = CheckoutGracePolicy.DefaultGraceMinutes;
    public string PolicyVersion { get; private set; } = CheckoutGracePolicy.DefaultPolicyVersion;
    public DateTime? PaymentStartedAtUtc { get; private set; }
    public bool IssuanceBlocked { get; private set; }
    public Guid? RewardSnapshotId { get; private set; }
    public string? RewardSnapshotJson { get; private set; }
    public DateTime? RewardStartedAtUtc { get; private set; }
    public bool RewardReleased { get; private set; }
    public string? PaymentKey { get; private set; }
    public string? ProviderPaymentId { get; private set; }
    public CheckoutPaymentState PaymentState { get; private set; }
    public string? TechnicalRefundKey { get; private set; }
    public string? ProviderRefundId { get; private set; }
    public long OwnerVersion { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? ClosedAt { get; private set; }

    public static CheckoutAttempt Start(
        Order order,
        bool gold,
        bool points,
        string? idempotencyKey = null,
        Guid? quoteId = null,
        int graceMinutes = CheckoutGracePolicy.DefaultGraceMinutes,
        string policyVersion = CheckoutGracePolicy.DefaultPolicyVersion,
        DateTime? nowUtc = null,
        Guid? attemptId = null)
    {
        CheckoutGracePolicy.ValidateGraceMinutes(graceMinutes);
        order.StartPayment();
        var utc = nowUtc ?? DateTime.UtcNow;
        return new CheckoutAttempt
        {
            Id = attemptId ?? Guid.NewGuid(),
            OrderId = order.Id,
            UserId = order.UserId,
            SessionId = order.SessionId.Value,
            ReservedTotal = order.TotalAmount,
            ApplyGoldUpgrade = gold,
            UseLoyaltyPoints = points,
            IdempotencyKey = idempotencyKey,
            QuoteId = quoteId,
            DebitState = CheckoutDebitState.None,
            GraceMinutes = graceMinutes,
            PolicyVersion = policyVersion,
            OwnerVersion = order.CheckoutVersion,
            CreatedAt = utc
        };
    }

    public void RecordPaymentStart(Order order, DateTime startedAtUtc)
    {
        VerifyOwner(order);
        PaymentStartedAtUtc ??= startedAtUtc;
    }

    public void FreezeReward(Order order, Guid snapshotId, string json)
    {
        VerifyOwner(order);
        if (RewardSnapshotId != null || PaymentState != CheckoutPaymentState.None)
            throw new DomainException("Reward preparation already completed.");
        RewardSnapshotId = snapshotId;
        RewardSnapshotJson = json;
    }

    public void StartReward(Order order, DateTime startedAt)
    {
        VerifyOwner(order);
        if (RewardReleased || RewardSnapshotId is null || RewardStartedAtUtc != null)
            throw new DomainException("Invalid reward start.");
        RewardStartedAtUtc = startedAt;
    }

    public void ConfirmRewardRelease(Guid snapshotId)
    {
        if (RewardSnapshotId != snapshotId ||
            PaymentState is not (CheckoutPaymentState.Declined or CheckoutPaymentState.TechnicalRefunded))
            throw new DomainException("Reward release requires a terminal failed attempt.");
        RewardReleased = true;
    }

    public void BeginPaymentDispatch(Order order, string paymentKey, decimal amountToPay, string currency, DateTime startedAtUtc)
    {
        VerifyOwner(order);
        PaymentKey ??= paymentKey;
        AmountToPay ??= amountToPay;
        ChargeCurrency ??= currency;
        PaymentStartedAtUtc ??= startedAtUtc;
        if (PaymentState == CheckoutPaymentState.None)
            PaymentState = CheckoutPaymentState.Dispatched;
    }

    public void ObservePaymentSucceeded(Order order, string providerPaymentId)
    {
        VerifyOwner(order);
        ProviderPaymentId = providerPaymentId;
        PaymentState = CheckoutPaymentState.Succeeded;
        PaymentRecoveryAttempts = 0;
        NextRecoveryAtUtc = null;
    }

    public void ObservePaymentDeclined(Order order, bool rewardUnavailable = false)
    {
        VerifyOwner(order);
        PaymentState = CheckoutPaymentState.Declined;
        FailureCode = rewardUnavailable ? "Loyalty.Unavailable" : "Payment.Failed";
        FailureDescription = rewardUnavailable ? "Reward conditions unavailable. Retry later." : "Payment declined.";
    }

    public void ObservePaymentUnknown(Order order)
    {
        VerifyOwner(order);
        PaymentState = CheckoutPaymentState.Unknown;
    }

    public void BeginTechnicalRefund(Order order, string refundKey)
    {
        VerifyOwner(order);
        TechnicalRefundKey ??= refundKey;
        PaymentState = CheckoutPaymentState.TechnicalRefundPending;
        PaymentRecoveryAttempts = 0;
        NextRecoveryAtUtc = null;
    }

    public void SchedulePaymentRecovery(Order order, DateTime nowUtc, string? refundId = null)
    {
        VerifyOwner(order);
        if (!string.IsNullOrWhiteSpace(refundId)) ProviderRefundId ??= refundId;
        if (++PaymentRecoveryAttempts >= MaxCompensationAttempts)
        {
            MarkPaymentReconciliationRequired(order, "Payment evidence unresolved after repeated lookups.");
            return;
        }

        NextRecoveryAtUtc = nowUtc.AddSeconds(15 * (1 << (PaymentRecoveryAttempts - 1)));
    }

    public void ConfirmTechnicalRefunded(Order order, string? providerRefundId)
    {
        VerifyOwner(order);
        ProviderRefundId = providerRefundId;
        PaymentState = CheckoutPaymentState.TechnicalRefunded;
        NextRecoveryAtUtc = null;
        LastCompensationError = null;
    }

    public void MarkPaymentReconciliationRequired(Order order, string error)
    {
        VerifyOwner(order);
        PaymentState = CheckoutPaymentState.ReconciliationRequired;
        NextRecoveryAtUtc = null;
        LastCompensationError = error.Length > 500 ? error[..500] : error;
    }

    public void MarkIssuanceBlocked(Order order, string failureCode, string? description = null)
    {
        VerifyOwner(order);
        IssuanceBlocked = true;
        FailureCode = failureCode;
        FailureDescription = description;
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
        NextRecoveryAtUtc = DateTime.UtcNow;
    }

    public void ConfirmDebitRefunded(Order order)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.Refunded;
        NextRecoveryAtUtc = null;
        LastCompensationError = null;
    }

    public void RecordRefundFailure(Order order, string error, bool permanent, DateTime nowUtc)
    {
        VerifyOwner(order);
        CompensationAttempts++;
        LastCompensationError = error.Length > 500 ? error[..500] : error;
        if (permanent || CompensationAttempts >= MaxCompensationAttempts)
        {
            DebitState = CheckoutDebitState.ReconciliationRequired;
            NextRecoveryAtUtc = null;
            return;
        }

        DebitState = CheckoutDebitState.RefundPending;
        var backoffSeconds = Math.Min(300, 15 * (1 << Math.Min(4, CompensationAttempts - 1)));
        NextRecoveryAtUtc = nowUtc.AddSeconds(backoffSeconds);
    }

    public void MarkDebitReconciliationRequired(Order order, string? error = null)
    {
        VerifyOwner(order);
        DebitState = CheckoutDebitState.ReconciliationRequired;
        NextRecoveryAtUtc = null;
        if (error is not null)
            LastCompensationError = error.Length > 500 ? error[..500] : error;
    }

    public void TakeOver(Order order)
    {
        VerifyOwner(order);
        OwnerVersion = order.RenewCheckoutOwnership();
    }

    public void Close(Order order, string? failureCode = null, string? description = null, string? previewJson = null, DateTime? closedAtUtc = null)
    {
        VerifyOwner(order);
        FailureCode ??= failureCode;
        FailureDescription ??= description;
        FailurePreviewJson = previewJson;
        ClosedAt = closedAtUtc ?? DateTime.UtcNow;
    }

    private void VerifyOwner(Order order)
    {
        if (ClosedAt is not null || order.Id != OrderId || order.CheckoutVersion != OwnerVersion)
            throw new DomainException("Checkout attempt ownership has changed.");
    }
}
