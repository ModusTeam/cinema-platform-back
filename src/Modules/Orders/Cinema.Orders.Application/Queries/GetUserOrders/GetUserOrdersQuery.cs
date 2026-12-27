using Cinema.Application.Common.Interfaces;
using Cinema.Application.Orders.Dtos;
using Cinema.Application.Orders.Queries;
using Cinema.Domain.Shared;
using Mapster;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Queries.GetUserOrders;

public record GetUserOrdersQuery(Guid UserId, int Limit = 100, int Skip = 0) : IRequest<Result<List<OrderDto>>>;

public class GetUserOrdersQueryHandler(IApplicationDbContext context) 
    : IRequestHandler<GetUserOrdersQuery, Result<List<OrderDto>>>
{
    public async Task<Result<List<OrderDto>>> Handle(GetUserOrdersQuery request, CancellationToken ct)
    {
        int take = request.Limit <= 0 ? 100 : Math.Min(request.Limit, 200);
        int skip = Math.Max(request.Skip, 0);

        var orders = await context.Orders
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(o => o.UserId == request.UserId)
            .OrderByDescending(o => o.BookingDate)
            .ThenByDescending(o => o.Id)
            .Skip(skip)
            .Take(take)
            .ProjectToType<OrderDto>() 
            .ToListAsync(ct);

        await OrderHistoryTickets.PopulateAsync(context, orders, ct);

        return Result.Success(orders);
    }
}
