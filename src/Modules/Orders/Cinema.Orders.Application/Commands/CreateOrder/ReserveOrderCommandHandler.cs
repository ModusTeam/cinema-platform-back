using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Commands.CreateOrder;

public class ReserveOrderCommandHandler(
    IOrderReservationService reservationService,
    ICurrentUserService currentUser,
    ISeatLockingService seatLockingService,
    IApplicationDbContext context) : IRequestHandler<ReserveOrderCommand, Result<ReservedOrderDto>>
{
    public async Task<Result<ReservedOrderDto>> Handle(ReserveOrderCommand request, CancellationToken ct)
    {
        if (currentUser.UserId is not Guid userId)
            return Result.Failure<ReservedOrderDto>(new Error("Auth.Required", "User not authenticated"));

        if (request.RequestId is not string key)
            return await ReserveAsync(request, userId, ct);

        Guid[] seats = request.SeatIds.Order().ToArray();
        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
            // Serialize retries before touching Redis. The full key, never its hash, selects the response.
            string scope = $"reservation:{userId:N}:{key}";
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({scope}, 0))", ct);
            var prior = await context.ReservationReceipts.AsNoTracking()
                .SingleOrDefaultAsync(r => r.UserId == userId && r.RequestId == key, ct);
            if (prior is not null)
            {
                if (prior.SessionId != request.SessionId || !prior.SeatIds.SequenceEqual(seats))
                    return Result.Failure<ReservedOrderDto>(new Error("Order.IdempotencyConflict",
                        "This reservation key was used with different parameters."));
                return Result.Success(new ReservedOrderDto(prior.OrderId.Value, prior.TotalAmount, prior.Status));
            }

            var result = await ReserveAsync(request, userId, ct);
            if (result.IsFailure) return result;
            context.ReservationReceipts.Add(new ReservationReceipt
            {
                UserId = userId,
                RequestId = key,
                SessionId = request.SessionId,
                SeatIds = seats,
                OrderId = new EntityId<Order>(result.Value.Id),
                TotalAmount = result.Value.TotalAmount,
                Status = result.Value.Status
            });
            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        });
    }

    private async Task<Result<ReservedOrderDto>> ReserveAsync(ReserveOrderCommand request, Guid userId, CancellationToken ct)
    {
        Result<Guid> reservation = await OrderReservationWorkflow.ReserveAsync(
            reservationService, seatLockingService, userId, request.SessionId, request.SeatIds, ct);
        if (reservation.IsFailure)
            return Result.Failure<ReservedOrderDto>(reservation.Error);

        ReservedOrderDto order = await context.Orders.AsNoTracking()
            .Where(candidate => candidate.Id == new EntityId<Order>(reservation.Value))
            .Select(candidate => new ReservedOrderDto(candidate.Id.Value, candidate.TotalAmount, candidate.Status.ToString()))
            .SingleAsync(ct);
        return Result.Success(order);
    }
}
