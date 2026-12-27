namespace Cinema.Application.Common.Interfaces;

public interface ILoyaltyService
{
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
    IReadOnlyCollection<string>? PreviousMonthPendingGoldOrderIds = null);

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
    string CreatedAt);
