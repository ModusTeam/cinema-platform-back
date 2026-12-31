using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Shared;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using MediatR;

namespace Cinema.Application.Account.Queries.GetLoyaltyTransactions;

public record GetLoyaltyTransactionsQuery(int Limit = 20, int Skip = 0)
    : IRequest<Result<LoyaltyTransactionHistoryVm>>;

public record LoyaltyTransactionHistoryVm(
    IReadOnlyCollection<LoyaltyTransactionVm> Transactions,
    int TotalCount,
    int Limit,
    int Skip);

public record LoyaltyTransactionVm(
    string Id,
    string Type,
    int Points,
    int BalanceAfter,
    string? OrderId,
    string Description,
    string CreatedAt,
    string? ExpiresAt,
    string? MovieTitle,
    string Category);

public class GetLoyaltyTransactionsQueryHandler(
    ILoyaltyService loyaltyService,
    ICurrentUserService currentUser,
    IApplicationDbContext db)
    : IRequestHandler<GetLoyaltyTransactionsQuery, Result<LoyaltyTransactionHistoryVm>>
{
    public async Task<Result<LoyaltyTransactionHistoryVm>> Handle(
        GetLoyaltyTransactionsQuery request,
        CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId == null)
            return Result.Failure<LoyaltyTransactionHistoryVm>(new Error("Auth.Required", "User not authenticated"));

        var limit = Math.Clamp(request.Limit, 1, 100);
        var skip = Math.Max(request.Skip, 0);
        var history = await loyaltyService.GetUserTransactionHistoryAsync(userId.Value, limit, skip, ct);

        var ids = history.Transactions
            .Select(t => Guid.TryParse(t.OrderId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct().Select(id => new EntityId<Order>(id)).ToArray();
        var titles = await db.Orders.AsNoTracking()
            .Where(o => o.UserId == userId.Value && ids.Contains(o.Id))
            .Select(o => new { o.Id, Title = o.Session!.Movie!.Title })
            .ToDictionaryAsync(o => o.Id.Value, o => o.Title, ct);
        var transactions = history.Transactions
            .Select(t => new LoyaltyTransactionVm(
                t.Id,
                t.Type,
                t.Points,
                t.BalanceAfter,
                Guid.TryParse(t.OrderId, out var id) && titles.ContainsKey(id) ? t.OrderId : null,
                t.Description,
                t.CreatedAt,
                t.ExpiresAt,
                titles.GetValueOrDefault(id),
                t.Category ?? t.Type))
            .ToList();

        return Result.Success(new LoyaltyTransactionHistoryVm(
            transactions,
            history.TotalCount,
            limit,
            skip));
    }
}
