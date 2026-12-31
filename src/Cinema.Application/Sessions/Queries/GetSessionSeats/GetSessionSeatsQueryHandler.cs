using Cinema.Application.Common.Interfaces;
using Cinema.Application.Sessions.Queries.GetSessionSeats;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Sessions.Queries.GetSessionSeats;

public class GetSessionSeatsQueryHandler(
    IApplicationDbContext context,
    IPriceCalculator priceCalculator,
    ISeatLockingService seatLockingService,
    ISeatTypeProvider seatTypeProvider,
    ICurrentUserService currentUserService)
    : IRequestHandler<GetSessionSeatsQuery, Result<SessionSeatsVm>>
{
    public async Task<Result<SessionSeatsVm>> Handle(GetSessionSeatsQuery request, CancellationToken ct)
    {
        var sessionId = new EntityId<Session>(request.SessionId);
        
        var session = await context.Sessions
            .AsNoTracking()
            .Include(s => s.Movie)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall)
            .ThenInclude(h => h!.Cinema)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);

        if (session == null)
            return Result.Failure<SessionSeatsVm>(new Error("Session.NotFound", "Session not found"));
        
        var allHallSeats = await context.Seats
            .AsNoTracking()
            .Where(s => s.HallId == session.HallId)
            .OrderBy(s => s.RowLabel).ThenBy(s => s.Number)
            .ToListAsync(ct);

        int physicalCapacity = allHallSeats.Count;
        int maintenanceSeatCount = allHallSeats.Count(s => s.Status == SeatStatus.Maintenance);
        var seats = allHallSeats.Where(s => s.Status == SeatStatus.Active).ToList();
        int serviceableCapacity = seats.Count;
        
        var activeTickets = await context.Tickets
             .AsNoTracking()
             .Where(t => t.SessionId == sessionId && 
                         (t.TicketStatus == TicketStatus.Reserved || t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Used))
             .Select(t => new { t.SeatId, t.TicketStatus })
             .ToListAsync(ct);

        var soldConfirmedSeatIds = activeTickets
            .Where(t => t.TicketStatus is TicketStatus.Valid or TicketStatus.Used)
            .Select(t => t.SeatId)
            .ToHashSet();
        var reservedSeatIds = activeTickets
            .Where(t => t.TicketStatus == TicketStatus.Reserved && !soldConfirmedSeatIds.Contains(t.SeatId))
            .Select(t => t.SeatId)
            .ToHashSet();
        var ticketOccupiedSet = soldConfirmedSeatIds.Union(reservedSeatIds).ToHashSet();
        
        var availableSeatGuids = seats
            .Where(s => !ticketOccupiedSet.Contains(s.Id))
            .Select(s => s.Id.Value)
            .ToList();
        Guid? currentUserId = currentUserService.UserId;
        var locks = await seatLockingService.GetSeatLocksAsync(request.SessionId, availableSeatGuids, currentUserId, ct);
        var locksBySeatId = locks.ToDictionary(seatLock => seatLock.SeatId);
        
        var pricing = await context.Pricings
            .Include(p => p.PricingItems)
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == session.PricingId, ct);

        if (pricing == null)
            return Result.Failure<SessionSeatsVm>(new Error("Pricing.NotFound", "Pricing not configured"));

        var seatDtos = new List<SeatDto>(seats.Count);
        var priceCache = new Dictionary<EntityId<SeatType>, decimal>();
        int soldCount = 0;
        int reservedCount = 0;
        int lockedCount = 0;
        int availableCount = 0;

        foreach (var seat in seats)
        {
            if (!priceCache.TryGetValue(seat.SeatTypeId, out var price))
            {
                try
                {
                    price = priceCalculator is IS4PriceCalculator s4
                        ? s4.CalculateTicketPrice(
                            pricing, seat.SeatTypeId, session.StartTime,
                            session.FormatTechnology?.Name, session.EventType, session.Hall?.Cinema?.TimeZone).TotalPrice
                        : priceCalculator.CalculatePrice(pricing, seat.SeatTypeId, session.StartTime);
                }
                catch (PricingConflictException ex)
                {
                    return Result.Failure<SessionSeatsVm>(new Error("Pricing.Conflict", ex.Message));
                }
                catch (PriceNotConfiguredException ex)
                {
                    return Result.Failure<SessionSeatsVm>(new Error("Pricing.NotConfigured", ex.Message));
                }
                priceCache[seat.SeatTypeId] = price;
            }

            var isSoldConfirmed = soldConfirmedSeatIds.Contains(seat.Id);
            var isReserved = !isSoldConfirmed && reservedSeatIds.Contains(seat.Id);
            var isTicketOccupied = isSoldConfirmed || isReserved;
            locksBySeatId.TryGetValue(seat.Id.Value, out var seatLock);
            var isLocked = !isTicketOccupied && seatLock is not null;
            var isAvailable = !isTicketOccupied && !isLocked;

            if (isSoldConfirmed) soldCount++;
            else if (isReserved) reservedCount++;
            else if (isLocked) lockedCount++;
            else availableCount++;

            var availabilityStatus = isSoldConfirmed ? "Sold"
                : isReserved ? "Reserved"
                : isLocked ? "Locked"
                : "Available";
            
            var typeName = seatTypeProvider.GetName(seat.SeatTypeId);

            seatDtos.Add(new SeatDto(
                seat.Id.Value,
                seat.GridX,
                seat.Number,
                seat.RowLabel,
                seat.GridX,
                seat.GridY,
                typeName,
                price,
                IsAvailable: isAvailable,
                IsSold: isTicketOccupied,
                IsLocked: isLocked
            )
            {
                IsLockedByCurrentUser = isLocked && currentUserId.HasValue
                    && seatLock?.IsLockedByCurrentUser == true,
                PhysicalStatus = seat.Status.ToString(),
                AvailabilityStatus = availabilityStatus,
                IsReserved = isReserved
            });
        }
        
        var vm = new SessionSeatsVm(
            session.Id.Value,
            session.HallId.Value,
            session.Movie?.Title ?? "Unknown Movie",
            session.StartTime,
            seatDtos
        )
        {
            PhysicalCapacity = physicalCapacity,
            ServiceableCapacity = serviceableCapacity,
            MaintenanceSeatCount = maintenanceSeatCount,
            AvailableSeatCount = availableCount,
            LockedSeatCount = lockedCount,
            ReservedSeatCount = reservedCount,
            SoldSeatCount = soldCount
        };

        return Result.Success(vm);
    }
}
