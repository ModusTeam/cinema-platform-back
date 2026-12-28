using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Application.Orders.Commands.CreateOrder;

public class CreateOrderCommandHandler(
    IOrderReservationService reservationService,
    ICurrentUserService currentUser,
    ISeatLockingService seatLockingService,
    IOrderCheckoutOrchestrator checkoutOrchestrator,
    ILogger<CreateOrderCommandHandler> logger,
    IApplicationDbContext? context = null) : IRequestHandler<CreateOrderCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateOrderCommand request, CancellationToken ct)
    {
        Guid? userId = currentUser.UserId;
        if (context is not null && userId.HasValue)
        {
            var canonicalSeats = request.SeatIds.Distinct().Order().ToList();
            if (!string.IsNullOrEmpty(request.IdempotencyKey))
            {
                var priorAttempt = await context.CheckoutAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(a => a.UserId == userId.Value && a.IdempotencyKey == request.IdempotencyKey, ct);
                if (priorAttempt is not null)
                {
                    var priorSeats = await context.Tickets.IgnoreQueryFilters().AsNoTracking()
                        .Where(t => t.OrderId == priorAttempt.OrderId)
                        .Select(t => t.SeatId.Value)
                        .ToListAsync(ct);
                    priorSeats.Sort();
                    if (priorAttempt.SessionId != request.SessionId ||
                        !priorSeats.SequenceEqual(canonicalSeats) ||
                        priorAttempt.ApplyGoldUpgrade != request.ApplyGoldUpgrade ||
                        priorAttempt.UseLoyaltyPoints != request.UseLoyaltyPoints ||
                        priorAttempt.QuoteId != request.QuoteId)
                    {
                        return Result.Failure<Guid>(new Error(
                            "Order.IdempotencyConflict",
                            "This checkout key was used with different parameters."));
                    }

                    return await checkoutOrchestrator.ProcessCheckoutAsync(
                        userId.Value,
                        priorAttempt.OrderId.Value,
                        request.ApplyGoldUpgrade,
                        request.UseLoyaltyPoints,
                        request.PaymentToken,
                        ct,
                        request.QuoteId,
                        request.IdempotencyKey);
                }
            }

            if (request.QuoteId.HasValue)
            {
                var quote = await context.CheckoutQuotes.AsNoTracking()
                    .SingleOrDefaultAsync(q => q.Id == request.QuoteId.Value && q.UserId == userId.Value, ct);
                if (quote?.OrderId is { } existingOrderId &&
                    quote.SessionId.Value == request.SessionId &&
                    quote.SeatIds.SequenceEqual(canonicalSeats))
                {
                    var pendingOrder = await context.Orders.AsNoTracking()
                        .SingleOrDefaultAsync(o => o.Id == existingOrderId && o.UserId == userId.Value && o.Status == OrderStatus.Pending, ct);
                    if (pendingOrder is not null)
                    {
                        return await checkoutOrchestrator.ProcessCheckoutAsync(
                            userId.Value,
                            pendingOrder.Id.Value,
                            request.ApplyGoldUpgrade,
                            request.UseLoyaltyPoints,
                            request.PaymentToken,
                            ct,
                            request.QuoteId,
                            request.IdempotencyKey);
                    }
                }
            }
        }

        Result<Guid> reservationResult = await OrderReservationWorkflow.ReserveAsync(
            reservationService, seatLockingService, userId, request.SessionId, request.SeatIds, ct);
        if (reservationResult.IsFailure)
            return reservationResult;

        Guid orderId = reservationResult.Value;
        var checkoutResult = await checkoutOrchestrator.ProcessCheckoutAsync(
            userId!.Value,
            request.SessionId,
            request.SeatIds,
            orderId,
            request.ApplyGoldUpgrade,
            request.UseLoyaltyPoints,
            request.PaymentToken,
            ct,
            request.QuoteId,
            request.IdempotencyKey);

        if (checkoutResult.IsFailure)
        {
            logger.LogWarning("Checkout failed for Order {OrderId} by User {UserId}. Error: {Error}", orderId, userId.Value, checkoutResult.Error);
        }

        return checkoutResult;
    }
}
