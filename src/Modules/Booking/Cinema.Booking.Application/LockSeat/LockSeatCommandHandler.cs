using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Seats.Dtos;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Seats.Commands.LockSeat;

public class LockSeatCommandHandler(
    ISeatLockingService seatLockingService,
    ICurrentUserService currentUser,
    IApplicationDbContext? context = null
) : IRequestHandler<LockSeatCommand, Result<LockSeatResponse>>
{
    public async Task<Result<LockSeatResponse>> Handle(LockSeatCommand request, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId == null) return Result.Failure<LockSeatResponse>(new Error("Auth", "Unauthorized"));

        if (context is not null)
        {
            var sessionId = new EntityId<Session>(request.SessionId);
            var seatId = new EntityId<Seat>(request.SeatId);
            var session = await context.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
            if (session is null)
                return Result.Failure<LockSeatResponse>(new Error("Session.NotFound", "Session not found."));
            var seat = await context.Seats.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seatId && s.HallId == session.HallId, ct);
            if (seat is null)
                return Result.Failure<LockSeatResponse>(new Error("Seat.NotFound", "Seat not found in session hall."));
            if (seat.Status != SeatStatus.Active)
                return Result.Failure<LockSeatResponse>(new Error("Seat.NotActive", "Seat is under maintenance and unavailable for booking."));
        }
        
        var result = await seatLockingService.LockSeatAsync(request.SessionId, request.SeatId, userId.Value, ct);
        
        if (result.IsFailure)
        {
            return Result.Failure<LockSeatResponse>(result.Error);
        }

        var response = new LockSeatResponse(
            Locked: true,
            Message: "Seat successfully locked.",
            ExpiresAt: DateTime.UtcNow.AddMinutes(OrderConstants.SeatLockDurationMinutes),
            SessionId: request.SessionId,
            SeatId: request.SeatId
        );
        
        return Result.Success(response);
    }
}
