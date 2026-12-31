using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Queries.GetOrderStatus;

public record GetOrderStatusQuery(Guid OrderId) : IRequest<Result<OrderStatusDto>>;

public record OrderStatusDto(Guid Id, string Status, string? DebitState = null, string? PaymentState = null);

public class GetOrderStatusQueryHandler(
    IApplicationDbContext context,
    ICurrentUserService currentUser) : IRequestHandler<GetOrderStatusQuery, Result<OrderStatusDto>>
{
    public async Task<Result<OrderStatusDto>> Handle(GetOrderStatusQuery request, CancellationToken ct)
    {
        Guid? userId = currentUser.UserId;
        if (userId is null)
            return Result.Failure<OrderStatusDto>(new Error("Auth.Required", "User not authenticated"));

        var order = await context.Orders.AsNoTracking()
            .Where(candidate => candidate.Id == new EntityId<Order>(request.OrderId) && candidate.UserId == userId)
            .Select(candidate => new { Id = candidate.Id.Value, Status = candidate.Status.ToString() })
            .SingleOrDefaultAsync(ct);
        if (order is null)
            return Result.Failure<OrderStatusDto>(new Error("Order.NotFound", "Order not found or unauthorized."));

        var attempt = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.OrderId == new EntityId<Order>(request.OrderId))
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new
            {
                DebitState = a.DebitState == CheckoutDebitState.None ? null : a.DebitState.ToString(),
                PaymentState = a.PaymentState == CheckoutPaymentState.None ? null : a.PaymentState.ToString()
            })
            .FirstOrDefaultAsync(ct);

        return Result.Success(new OrderStatusDto(order.Id, order.Status, attempt?.DebitState, attempt?.PaymentState));
    }
}
