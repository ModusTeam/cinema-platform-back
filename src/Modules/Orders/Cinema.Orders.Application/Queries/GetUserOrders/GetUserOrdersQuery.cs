using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Orders.Dtos;
using Cinema.Application.Orders.Queries;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using Mapster;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Queries.GetUserOrders;

public record GetUserOrdersQuery(Guid UserId, int Limit = 100, int Skip = 0) : IRequest<Result<List<OrderDto>>>;

public class GetUserOrdersQueryHandler(
    IApplicationDbContext context,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null) 
    : IRequestHandler<GetUserOrdersQuery, Result<List<OrderDto>>>
{
    public async Task<Result<List<OrderDto>>> Handle(GetUserOrdersQuery request, CancellationToken ct)
    {
        int take = request.Limit <= 0 ? 100 : Math.Min(request.Limit, 200);
        int skip = Math.Max(request.Skip, 0);

        IQueryable<Order> query = context.Orders
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(o => o.UserId == request.UserId);

        // S6 #4: Manager (without Admin/Support) only views orders belonging to their assigned cinema(s).
        if (currentUser is not null && cinemaAccess is not null &&
            !currentUser.IsInRole(Roles.Admin) && !currentUser.IsInRole(Roles.Support) &&
            currentUser.IsInRole(Roles.Manager))
        {
            if (currentUser.UserId is null)
                return Result.Failure<List<OrderDto>>(new Error("Auth.Required", "User not authenticated."));
            var assignedIds = await cinemaAccess.GetAssignedCinemaIdsAsync(currentUser.UserId.Value, ct);
            var assignedEntities = assignedIds.Select(id => (EntityId<CinemaVenue>?)new EntityId<CinemaVenue>(id)).ToList();
            query = query.Where(o => o.Session != null && o.Session.Hall != null && assignedEntities.Contains(o.Session.Hall.CinemaId));
        }

        var orders = await query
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
