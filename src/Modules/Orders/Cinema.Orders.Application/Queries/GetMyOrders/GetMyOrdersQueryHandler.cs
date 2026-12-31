using System.Globalization;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Orders.Dtos;
using Cinema.Application.Orders.Queries;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using Mapster;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Queries.GetMyOrders;

public class GetMyOrdersQueryHandler(
    IApplicationDbContext context,
    ICurrentUserService currentUser) : IRequestHandler<GetMyOrdersQuery, Result<OrderHistoryVm>>
{
    private const int DefaultPageLimit = 100;
    private const int MaxPageLimit = 100;

    public async Task<Result<OrderHistoryVm>> Handle(GetMyOrdersQuery request, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId == null) 
            return Result.Failure<OrderHistoryVm>(new Error("Auth.Required", "User not authenticated"));

        if (request.Limit is < 1 or > MaxPageLimit)
            return Result.Failure<OrderHistoryVm>(new Error("Pagination.InvalidLimit", $"Limit must be between 1 and {MaxPageLimit}."));
        if (request.Skip is < 0)
            return Result.Failure<OrderHistoryVm>(new Error("Pagination.InvalidSkip", "Skip must be non-negative."));

        DateTime? cursorTime = null;
        EntityId<Order>? cursorId = null;
        if (!string.IsNullOrWhiteSpace(request.Cursor))
        {
            if (!TryParseCursor(request.Cursor, out var parsedTime, out var parsedId))
                return Result.Failure<OrderHistoryVm>(new Error("Pagination.InvalidCursor", "Invalid versioned history cursor."));
            cursorTime = parsedTime;
            cursorId = new EntityId<Order>(parsedId);
        }

        var now = DateTime.UtcNow;
        int take = request.Limit ?? DefaultPageLimit;
        int skip = cursorTime.HasValue ? 0 : (request.Skip ?? 0);

        var activeBase = context.Orders
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(o => o.UserId == userId)
            .Where(o => o.Session!.StartTime > now)
            .Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Failed && o.Status != OrderStatus.Expired);
        int totalActiveCount = await activeBase.CountAsync(ct);
        var activeOrders = await activeBase
            .OrderBy(o => o.Session!.StartTime)
            .ThenBy(o => o.Id)
            .Take(MaxPageLimit)
            .ProjectToType<OrderDto>()
            .ToListAsync(ct);

        var pastBase = context.Orders
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(o => o.UserId == userId)
            .Where(o => o.Session!.StartTime <= now || o.Status == OrderStatus.Cancelled || o.Status == OrderStatus.Failed || o.Status == OrderStatus.Expired);

        int totalPastCount = await pastBase.CountAsync(ct);

        var pastQuery = pastBase;
        if (cursorTime.HasValue && cursorId.HasValue)
        {
            var ctTime = cursorTime.Value;
            var ctId = cursorId.Value;
            pastQuery = pastQuery.Where(o =>
                o.Session!.StartTime < ctTime ||
                (o.Session!.StartTime == ctTime && o.Id.CompareTo(ctId) < 0));
        }

        var pastPageRaw = await pastQuery
            .OrderByDescending(o => o.Session!.StartTime)
            .ThenByDescending(o => o.Id)
            .Skip(skip)
            .Take(take + 1)
            .Select(o => new
            {
                Order = o,
                SessionStart = o.Session!.StartTime
            })
            .ToListAsync(ct);

        bool hasMorePast = pastPageRaw.Count > take;
        var pageItems = hasMorePast ? pastPageRaw.Take(take).ToList() : pastPageRaw;
        string? nextPastCursor = hasMorePast && pageItems.Count > 0
            ? FormatCursor(pageItems[^1].SessionStart, pageItems[^1].Order.Id.Value)
            : null;

        var pastOrders = pageItems.Select(x => x.Order.Adapt<OrderDto>()).ToList();

        await OrderHistoryTickets.PopulateAsync(context, activeOrders.Concat(pastOrders).ToList(), ct);

        return Result.Success(new OrderHistoryVm
        {
            ActiveOrders = activeOrders,
            TotalActiveCount = totalActiveCount,
            PastOrders = pastOrders,
            TotalPastCount = totalPastCount,
            NextPastCursor = nextPastCursor
        });
    }

    public static string FormatCursor(DateTime sessionStartUtc, Guid orderId)
        => $"v1:{sessionStartUtc.Ticks.ToString(CultureInfo.InvariantCulture)}:{orderId:D}";

    public static bool TryParseCursor(string cursor, out DateTime sessionStartUtc, out Guid orderId)
    {
        sessionStartUtc = default;
        orderId = default;
        var parts = cursor.Split(':');
        if (parts.Length != 3 || parts[0] != "v1") return false;
        if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
            return false;
        if (!Guid.TryParseExact(parts[2], "D", out orderId)) return false;
        sessionStartUtc = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }
}
