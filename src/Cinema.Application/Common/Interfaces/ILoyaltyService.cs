namespace Cinema.Application.Common.Interfaces;

public sealed record RewardPreparation(Guid UserId, Guid OrderId, Guid AttemptId, Guid SessionId,
    decimal Cash, string Currency, int PointsUsed, string EventType, bool Gold);
public sealed record RewardTransition(Guid UserId, Guid OrderId, Guid AttemptId, Guid SnapshotId, string Action);
public sealed record FrozenReward(Guid SnapshotId, string PolicyVersion, DateTime FixedAt, DateTime StartDeadline,
    string Tier, int RateBps, int PromoBps, int Reward, bool BirthdayEligible, int BirthdayExtra, string State);
public sealed record RewardDecision(Guid SnapshotId, string State, DateTime? StartedAt);

public interface ILoyaltyService
{
    Task<FrozenReward> PrepareRewardAsync(RewardPreparation input, CancellationToken ct);
    Task<RewardDecision> TransitionRewardAsync(RewardTransition input, CancellationToken ct);

    Task<(int Points, string Tier)> GetUserLoyaltyAsync(Guid userId, CancellationToken ct = default);

    Task<LoyaltyProfileDto> GetUserLoyaltyProfileAsync(Guid userId, CancellationToken ct = default);

    Task<LoyaltyTransactionHistoryDto> GetUserTransactionHistoryAsync(
        Guid userId,
        int limit,
        int skip,
        CancellationToken ct = default);

    Task<(bool IsAllowed, int PointsToDeduct, decimal AmountToPay)> CalculateDiscountAsync(
        Guid userId, decimal orderAmount, CancellationToken ct = default);

    Task<(bool Success, int BalanceAfter, string Error)> DeductPointsAsync(
        Guid userId, int amount, Guid orderId, string idempotencyKey, CancellationToken ct = default);

    Task<CheckoutDebitResolutionResult> ResolveCheckoutDebitAsync(
        Guid userId, Guid orderId, int amount, string idempotencyKey, bool closeIfAbsent, CancellationToken ct = default);

    Task<(bool Success, string Error)> RefundPointsAsync(
        Guid userId, int amount, Guid orderId, string idempotencyKey, CancellationToken ct = default);

    Task<(bool Success, string Error)> UseGoldUpgradeAsync(
        Guid userId, Guid orderId, CancellationToken ct = default);

    Task<(bool Success, string Error)> RollbackGoldUpgradeAsync(
        Guid userId, Guid orderId, CancellationToken ct = default);
}

public enum PointDebitStatus
{
    Applied,
    Rejected,
    Unknown
}

public record PointDebitOutcome(PointDebitStatus Status, int BalanceAfter, string Error);

public static class PointDebitClassifier
{
    public static PointDebitOutcome Classify(bool success, int balanceAfter, string? error)
    {
        if (success)
            return new PointDebitOutcome(PointDebitStatus.Applied, balanceAfter, string.Empty);

        var detail = error ?? string.Empty;
        if (detail.StartsWith("Loyalty service error:", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("Internal server error", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("reconciliation", StringComparison.OrdinalIgnoreCase))
        {
            return new PointDebitOutcome(PointDebitStatus.Unknown, 0, detail);
        }

        return new PointDebitOutcome(PointDebitStatus.Rejected, balanceAfter, detail);
    }
}

public enum CheckoutDebitResolutionStatus
{
    Applied,
    ClosedWithoutDebit,
    Unresolved,
    Conflict
}

public record CheckoutDebitResolutionResult(
    CheckoutDebitResolutionStatus Status,
    int BalanceAfter,
    string Error);

public record LoyaltyProfileDto(
    int Balance,
    int LifetimePoints,
    int YearPoints,
    int YearVisits,
    string Tier,
    string? TierExpiresAt,
    string? BalanceExpiresAt,
    bool IsBirthdayWeek,
    bool GoldUpgradeAvailable,
    string GoldUpgradeStatusReason = "not_eligible",
    string? GoldUpgradeOrderId = null,
    IReadOnlyCollection<string>? PreviousMonthPendingGoldOrderIds = null,
    int ExpiringPoints = 0,
    string BirthdayGiftStatus = "unknown",
    int BirthdayRemaining = 0,
    string? ExpirySourceKey = null);

public record LoyaltyTransactionHistoryDto(
    IReadOnlyCollection<LoyaltyTransactionDto> Transactions,
    int TotalCount);

public record LoyaltyTransactionDto(
    string Id,
    string Type,
    int Points,
    int BalanceAfter,
    string? OrderId,
    string Description,
    string CreatedAt,
    string? ExpiresAt = null, string? Category = null);
