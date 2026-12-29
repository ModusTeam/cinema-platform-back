using Cinema.Application.Common.Exceptions;
using Cinema.Application.Common.Interfaces;
using Cinema.Infrastructure.Grpc.Loyalty;
using Cinema.Infrastructure.Options;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cinema.Infrastructure.Services;

public class GrpcLoyaltyService(
    LoyaltyService.LoyaltyServiceClient client,
    ILogger<GrpcLoyaltyService> logger,
    IOptions<LoyaltySettings> loyaltyOptions) : ILoyaltyService, IAdminLoyaltyService
{
    private readonly string _apiKey = loyaltyOptions.Value.ApiKey
        ?? throw new InvalidOperationException("LoyaltySettings:ApiKey is not configured.");

    private static DateTime RewardInstant(string value) =>
        DateTimeOffset.ParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal).UtcDateTime;

    public async Task<FrozenReward> PrepareRewardAsync(RewardPreparation input, CancellationToken ct)
    {
        if (input.Cash < 0 || decimal.Round(input.Cash, 2) != input.Cash)
            throw new ArgumentOutOfRangeException(nameof(input));
        var response = await client.PrepareRewardAsync(new PrepareRewardRequest
        {
            UserId = input.UserId.ToString(), OrderId = input.OrderId.ToString(), AttemptId = input.AttemptId.ToString(),
            SessionId = input.SessionId.ToString(), Currency = input.Currency, PointsUsed = input.PointsUsed,
            CashMinor = (input.Cash * 100m).ToString("0", System.Globalization.CultureInfo.InvariantCulture),
            EventType = input.EventType, Gold = input.Gold
        }, headers: BuildMetadata(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
        return new FrozenReward(Guid.Parse(response.SnapshotId), response.PolicyVersion, RewardInstant(response.FixedAt),
            RewardInstant(response.StartDeadline), response.Tier, response.RateBps, response.PromoBps, response.Reward,
            response.BirthdayEligible, response.BirthdayExtra, response.State);
    }

    public async Task<RewardDecision> TransitionRewardAsync(RewardTransition input, CancellationToken ct)
    {
        var response = await client.TransitionRewardAsync(new TransitionRewardRequest
        {
            UserId = input.UserId.ToString(), OrderId = input.OrderId.ToString(), AttemptId = input.AttemptId.ToString(),
            SnapshotId = input.SnapshotId.ToString(), Action = input.Action
        }, headers: BuildMetadata(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
        return new RewardDecision(Guid.Parse(response.SnapshotId), response.State,
            string.IsNullOrWhiteSpace(response.StartedAt) ? null : RewardInstant(response.StartedAt));
    }

    private Metadata BuildMetadata() => new() { { "x-api-key", _apiKey } };

    public async Task<(int Points, string Tier)> GetUserLoyaltyAsync(
        Guid userId, CancellationToken ct = default)
    {
        var response = await client.GetBalanceAsync(
            new GetBalanceRequest { UserId = userId.ToString() },
            headers: BuildMetadata(), cancellationToken: ct);

        return (response.Balance, response.Tier.ToString());
    }

    public async Task<LoyaltyProfileDto> GetUserLoyaltyProfileAsync(
        Guid userId, CancellationToken ct = default)
    {
        var response = await client.GetFullProfileAsync(
            new GetFullProfileRequest { UserId = userId.ToString() },
            headers: BuildMetadata(), cancellationToken: ct);

        return new LoyaltyProfileDto(
            response.Balance,
            response.LifetimePoints,
            response.YearPoints,
            response.YearVisits,
            response.Tier.ToString(),
            string.IsNullOrWhiteSpace(response.TierExpiresAt) ? null : response.TierExpiresAt,
            string.IsNullOrWhiteSpace(response.BalanceExpiresAt) ? null : response.BalanceExpiresAt,
            response.IsBirthdayWeek,
            response.GoldUpgradeAvailable,
            string.IsNullOrWhiteSpace(response.GoldUpgradeStatusReason)
                ? (response.GoldUpgradeAvailable ? "available" : "not_eligible")
                : response.GoldUpgradeStatusReason,
            string.IsNullOrWhiteSpace(response.GoldUpgradeOrderId) ? null : response.GoldUpgradeOrderId,
            response.PreviousMonthPendingGoldOrderIds.ToList(),
            response.ExpiringPoints,
            string.IsNullOrEmpty(response.BirthdayGiftStatus) ? "unknown" : response.BirthdayGiftStatus,
            response.BirthdayRemaining,
            response.ExpirySourceKey);
    }


    public async Task<LoyaltyTransactionHistoryDto> GetUserTransactionHistoryAsync(
        Guid userId,
        int limit,
        int skip,
        CancellationToken ct = default)
    {
        var request = new GetTransactionsRequest
        {
            UserId = userId.ToString(),
            Limit = limit,
            Skip = skip
        };

        var response = await client.GetTransactionsAsync(
            request,
            headers: BuildMetadata(),
            cancellationToken: ct);

        var transactions = response.Transactions
            .Select(t => new LoyaltyTransactionDto(
                t.Id,
                t.Type,
                t.Points,
                t.BalanceAfter,
                string.IsNullOrWhiteSpace(t.OrderId) ? null : t.OrderId,
                t.Description,
                t.CreatedAt,
                string.IsNullOrWhiteSpace(t.ExpiresAt) ? null : t.ExpiresAt,
                string.IsNullOrWhiteSpace(t.Category) ? t.Type : t.Category))
            .ToList();

        return new LoyaltyTransactionHistoryDto(transactions, response.TotalCount);
    }
    public async Task<(bool IsAllowed, int PointsToDeduct, decimal AmountToPay)> CalculateDiscountAsync(
        Guid userId, decimal orderAmount, CancellationToken ct = default)
    {
        var response = await client.CalculateDiscountAsync(
            new CalculateDiscountRequest
            {
                UserId = userId.ToString(),
                OrderAmount = (double)orderAmount
            },
            headers: BuildMetadata(), cancellationToken: ct);

        return (response.IsAllowed, response.PointsToDeduct, (decimal)response.AmountToPay);
    }

    public async Task<(bool Success, int BalanceAfter, string Error)> DeductPointsAsync(
        Guid userId, int amount, Guid orderId, string idempotencyKey, CancellationToken ct = default)
    {
        try
        {
            var response = await client.DeductPointsAsync(
                new DeductPointsRequest
                {
                    UserId = userId.ToString(),
                    Amount = amount,
                    OrderId = orderId.ToString(),
                    IdempotencyKey = idempotencyKey
                },
                headers: BuildMetadata(), cancellationToken: ct);

            return (response.Success, response.BalanceAfter, response.ErrorMessage);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.FailedPrecondition)
        {
            logger.LogWarning(ex, "gRPC DeductPoints business rejection for user {UserId}: {Status}", userId, ex.StatusCode);
            return (false, 0, ex.Status.Detail);
        }
        catch (RpcException ex)
        {
            logger.LogError(ex, "gRPC DeductPoints outcome unknown for user {UserId}: {Status}", userId, ex.StatusCode);
            return (false, 0, $"Loyalty service error: {ex.Status.Detail}");
        }
    }

    public async Task<CheckoutDebitResolutionResult> ResolveCheckoutDebitAsync(
        Guid userId, Guid orderId, int amount, string idempotencyKey, bool closeIfAbsent, CancellationToken ct = default)
    {
        try
        {
            var response = await client.ResolveCheckoutDebitAsync(
                new ResolveCheckoutDebitRequest
                {
                    UserId = userId.ToString(),
                    OrderId = orderId.ToString(),
                    Amount = amount,
                    IdempotencyKey = idempotencyKey,
                    CloseIfAbsent = closeIfAbsent
                },
                headers: BuildMetadata(), cancellationToken: ct);

            var status = response.Status switch
            {
                Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.Applied =>
                    Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Applied,
                Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.ClosedWithoutDebit =>
                    Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.ClosedWithoutDebit,
                Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.Conflict =>
                    Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Conflict,
                _ => Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Unresolved
            };

            return new CheckoutDebitResolutionResult(status, response.BalanceAfter, response.ErrorMessage);
        }
        catch (RpcException ex)
        {
            logger.LogError(ex, "gRPC ResolveCheckoutDebit failed for user {UserId}, Order {OrderId}.", userId, orderId);
            return new CheckoutDebitResolutionResult(
                Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Unresolved,
                0,
                $"Loyalty service error: {ex.Status.Detail}");
        }
    }

    public async Task<(bool Success, string Error)> RefundPointsAsync(
        Guid userId, int amount, Guid orderId, string idempotencyKey, CancellationToken ct = default)
    {
        try
        {
            var response = await client.RefundPointsAsync(
                new RefundPointsRequest
                {
                    UserId = userId.ToString(),
                    Amount = amount,
                    OrderId = orderId.ToString(),
                    IdempotencyKey = idempotencyKey
                },
                headers: BuildMetadata(), cancellationToken: ct);

            return (response.Success, response.ErrorMessage);
        }
        catch (RpcException ex)
        {
            logger.LogError(ex,
                "gRPC RefundPoints failed for user {UserId}, Order {OrderId}. Manual reconciliation may be required.",
                userId, orderId);
            return (false, $"Loyalty service error during refund: {ex.Status.Detail}");
        }
    }

    public async Task<(bool Success, string Error)> UseGoldUpgradeAsync(
        Guid userId, Guid orderId, CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var response = await client.UseGoldUpgradeAsync(
                    new UseGoldUpgradeRequest { UserId = userId.ToString(), OrderId = orderId.ToString() },
                    headers: BuildMetadata(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
                return (response.Success, response.ErrorMessage);
            }
            catch (RpcException ex) when (attempt == 0 && !ct.IsCancellationRequested &&
                ex.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable or StatusCode.Internal)
            {
                logger.LogWarning(ex, "Ambiguous GOLD Use response for Order {OrderId}; replaying the same identity", orderId);
            }
            // Unresolved transport errors propagate. They must not masquerade as a
            // definitive business rejection and discard the durable recovery intent.
        }
    }

    public async Task<(bool Success, string Error)> RollbackGoldUpgradeAsync(
        Guid userId, Guid orderId, CancellationToken ct = default)
    {
        try
        {
            var response = await client.RollbackGoldUpgradeAsync(
                new RollbackGoldUpgradeRequest
                {
                    UserId = userId.ToString(),
                    OrderId = orderId.ToString()
                },
                headers: BuildMetadata(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);

            return (response.Success, response.ErrorMessage);
        }
        catch (RpcException ex)
        {
            logger.LogError(ex, "gRPC RollbackGoldUpgrade failed for user {UserId}, Order {OrderId}.", userId, orderId);
            return (false, $"Loyalty service error: {ex.Status.Detail}");
        }
    }

    public async Task<AdminUserBalanceDto> GetUserBalanceAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            var request = new GetAdminUserBalanceRequest { UserId = userId.ToString() };
            var response = await client.GetAdminUserBalanceAsync(request, headers: BuildMetadata(), cancellationToken: ct);
            
            return new AdminUserBalanceDto(response.Tier, response.Balance, response.LifetimePoints);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            throw new KeyNotFoundException(ex.Status.Detail);
        }
    }

    public async Task<AdminTransactionHistoryDto> GetTransactionHistoryAsync(Guid userId, int limit, int skip, CancellationToken ct)
    {
        var request = new GetAdminTransactionHistoryRequest { UserId = userId.ToString(), Limit = limit, Skip = skip };
        var response = await client.GetAdminTransactionHistoryAsync(request, headers: BuildMetadata(), cancellationToken: ct);

        var mappedTransactions = response.Transactions.Select(t => 
            new AdminTransactionDto(t.Id, t.Type, t.Points, t.BalanceAfter, t.OrderId, t.Description, t.CreatedAt));

        return new AdminTransactionHistoryDto(mappedTransactions);
    }

    public async Task<AdminModifyPointsDto> ModifyPointsAsync(Guid userId, string adminId, int points, string reason, CancellationToken ct, string? operationId = null)
    {
        try
        {
            var request = new ModifyUserPointsRequest
            {
                UserId = userId.ToString(),
                AdminId = adminId,
                Points = points,
                Reason = reason
            };
            if (!string.IsNullOrEmpty(operationId))
            {
                request.OperationId = operationId;
            }

            var response = await client.ModifyUserPointsAsync(request, headers: BuildMetadata(), cancellationToken: ct);
            
            return new AdminModifyPointsDto(Guid.Parse(response.UserId), response.Tier, response.Balance, response.Success);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
        {
            throw new IdempotencyConflictException(ex.Status.Detail);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.InvalidArgument)
        {
            throw new ArgumentException(ex.Status.Detail);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            throw new KeyNotFoundException(ex.Status.Detail);
        }
    }

    public async Task<AdminUsersListDto> GetUsersAsync(int limit, int skip, string? tierFilter, IEnumerable<Guid>? userIds, CancellationToken ct)
    {
        var request = new GetAdminUsersRequest 
        { 
            Limit = limit, 
            Skip = skip, 
            TierFilter = tierFilter?.Trim().ToUpperInvariant() ?? string.Empty
        };
        
        if (userIds != null)
        {
            request.UserIds.AddRange(userIds.Select(id => id.ToString()));
        }

        var response = await client.GetAdminUsersAsync(request, headers: BuildMetadata(), cancellationToken: ct);

        var profiles = response.Profiles.Select(p => 
            new AdminUserProfileDto(Guid.Parse(p.UserId), string.Empty, string.Empty, p.Tier, p.Balance, p.LifetimePoints));

        return new AdminUsersListDto(profiles, response.TotalCount);
    }

    public async Task<AdminGrantVipDto> GrantVipStatusAsync(Guid userId, string adminId, string reason, CancellationToken ct)
    {
        try
        {
            var request = new GrantVipStatusRequest
            {
                UserId = userId.ToString(),
                AdminId = adminId,
                Reason = reason
            };

            var response = await client.GrantVipStatusAsync(request, headers: BuildMetadata(), cancellationToken: ct);
            return new AdminGrantVipDto(Guid.Parse(response.UserId), response.NewTier, response.Success);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
        {
            throw new InvalidOperationException(ex.Status.Detail);
        }
    }

    public async Task<AdminGoldCompensationDto> CompensateGoldLossAsync(
        string compensationId, Guid userId, Guid orderId, string adminId, int points, string reason, CancellationToken ct)
    {
        try
        {
            var request = new CompensateGoldLossRequest
            {
                CompensationId = compensationId,
                UserId = userId.ToString(),
                OrderId = orderId.ToString(),
                AdminId = adminId,
                Points = points,
                Reason = reason
            };
            var response = await client.CompensateGoldLossAsync(request, headers: BuildMetadata(), cancellationToken: ct);
            return new AdminGoldCompensationDto(
                response.CompensationId,
                Guid.Parse(response.UserId),
                Guid.Parse(response.OrderId),
                response.Points,
                response.Balance,
                response.Tier,
                response.Success);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
        {
            throw new IdempotencyConflictException(ex.Status.Detail);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.InvalidArgument)
        {
            throw new ArgumentException(ex.Status.Detail);
        }
    }
}


