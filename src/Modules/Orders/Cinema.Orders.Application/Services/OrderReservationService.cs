using System.Data;
using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cinema.Application.Services;

public class OrderReservationService(
    IApplicationDbContext context,
    IPriceCalculator priceCalculator) : IOrderReservationService
{
    public async Task<Result<Guid>> ReserveOrderAsync(Guid userId, Guid sessionId, List<Guid> seatIds, CancellationToken ct)
    {
        if (seatIds.Count == 0 || seatIds.Count != seatIds.Distinct().Count())
            return Result.Failure<Guid>(new Error("Order.SeatsNotFound", "Mismatch in seat availability."));

        var strategy = context.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            // A keyed reservation commits its receipt in the caller's transaction.
            await using var transaction = context.Database.CurrentTransaction is null
                ? await context.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                : null;
            try
            {
                await context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                // Arbitration with lifecycle: Session SHARE -> Seats. No Hall lock here.
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM sessions WHERE id = {sessionId} FOR SHARE", ct);
                var rawSeatIds = seatIds.ToArray();
                
                var seats = await context.Seats
                    .FromSql($"SELECT * FROM seats WHERE id = ANY({rawSeatIds}) FOR UPDATE NOWAIT")
                    .ToListAsync(ct);

                if (seats.Count != seatIds.Count)
                    return Result.Failure<Guid>(new Error("Order.SeatsNotFound", "Mismatch in seat availability."));

                if (seats.Any(s => s.Status != SeatStatus.Active))
                    return Result.Failure<Guid>(new Error("Order.SeatsNotActive", "Seats not active."));
                
                var targetSeatIds = seatIds.Select(id => new EntityId<Seat>(id)).ToList();
                var areSeatsSold = await context.Tickets
                    .AnyAsync(t => targetSeatIds.Contains(t.SeatId) && 
                                   t.SessionId == new EntityId<Session>(sessionId) &&
                                   (t.TicketStatus == TicketStatus.Reserved || t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Used), ct);
                 
                if (areSeatsSold) return Result.Failure<Guid>(new Error("Order.SeatsSold", "Seats already sold."));
                 
                var session = await context.Sessions
                    .Include(s => s.Movie)
                    .Include(s => s.FormatTechnology)
                    .Include(s => s.Hall)
                    .ThenInclude(h => h!.Cinema)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == new EntityId<Session>(sessionId), ct);
                if (session == null) return Result.Failure<Guid>(new Error("Session.NotFound", "Session not found"));
                if (session.Movie?.Status == Cinema.Catalog.Domain.Enums.MovieStatus.Archived)
                    return Result.Failure<Guid>(new Error("Session.MovieArchived", "Ordinary ticket sales are disabled for Archived movies."));
                var nowUtc = DateTime.UtcNow;
                if (!session.CanAcceptNewSales(nowUtc))
                {
                    if (session.SalesOpenAt.HasValue && nowUtc < session.SalesOpenAt.Value &&
                        session.Status is SessionStatus.Scheduled or SessionStatus.OpenForSales)
                        return Result.Failure<Guid>(new Error("Session.SalesNotOpen", "Ticket sales for this session have not opened yet."));
                    return Result.Failure<Guid>(new Error("Session.NotAvailable", "Session is not available for booking."));
                }
                if (seats.Any(seat => seat.HallId != session.HallId))
                    return Result.Failure<Guid>(new Error("Order.SeatsNotFound", "Mismatch in seat availability."));

                // S5 #27: zero serviceable seats in hall blocks sales.
                var serviceableSeats = await context.Seats.AsNoTracking()
                    .CountAsync(s => s.HallId == session.HallId && s.Status == SeatStatus.Active, ct);
                if (serviceableSeats == 0)
                    return Result.Failure<Guid>(new Error("Session.NoServiceableSeats", "Hall has no serviceable seats available for sale."));

                var pricing = await context.Pricings.Include(p => p.PricingItems).AsNoTracking().FirstOrDefaultAsync(p => p.Id == session.PricingId, ct);
                if (pricing == null) return Result.Failure<Guid>(new Error("Pricing.NotFound", "Pricing not found"));

                var seatTypeIds = seats.Select(s => s.SeatTypeId).Distinct().ToList();
                var seatTypeNames = await context.SeatTypes.AsNoTracking()
                    .Where(st => seatTypeIds.Contains(st.Id))
                    .ToDictionaryAsync(st => st.Id, st => st.Name, ct);

                var standardSeatType = await context.SeatTypes.AsNoTracking()
                    .FirstOrDefaultAsync(st => st.Name.ToUpper() == "STANDARD", ct);

                var prices = new Dictionary<EntityId<Seat>, decimal>();
                var breakdowns = new Dictionary<EntityId<Seat>, TicketPriceBreakdown>();
                decimal? standardPriceSnapshot = null;

                try
                {
                    if (priceCalculator is IS4PriceCalculator s4)
                    {
                        var formatName = session.FormatTechnology?.Name;
                        var timeZone = session.Hall?.Cinema?.TimeZone;
                        foreach (var seat in seats)
                        {
                            var b = s4.CalculateTicketPrice(pricing, seat.SeatTypeId, session.StartTime, formatName, session.EventType, timeZone);
                            breakdowns.Add(seat.Id, b);
                            prices.Add(seat.Id, b.TotalPrice);
                        }

                        if (standardSeatType is not null)
                        {
                            try
                            {
                                standardPriceSnapshot = s4.CalculateTicketPrice(
                                    pricing, standardSeatType.Id, session.StartTime, formatName, session.EventType, timeZone).TotalPrice;
                            }
                            catch (PriceNotConfiguredException)
                            {
                                standardPriceSnapshot = null;
                            }
                            catch (PricingConflictException)
                            {
                                return Result.Failure<Guid>(new Error("Pricing.Conflict", "Conflicting Standard tariff rules."));
                            }
                        }
                    }
                    else
                    {
                        foreach (var seat in seats)
                        {
                            var p = priceCalculator.CalculatePrice(pricing, seat.SeatTypeId, session.StartTime);
                            breakdowns.Add(seat.Id, new TicketPriceBreakdown(p, 0m, 0m, p, pricing.Version));
                            prices.Add(seat.Id, p);
                        }
                    }
                }
                catch (PricingConflictException ex)
                {
                    return Result.Failure<Guid>(new Error("Pricing.Conflict", ex.Message));
                }
                catch (PriceNotConfiguredException ex)
                {
                    return Result.Failure<Guid>(new Error("Pricing.NotConfigured", ex.Message));
                }

                Order order = Order.CreateWithoutTickets(userId, session, seats, prices);
                List<Ticket> tickets = seats.Select(seat =>
                {
                    var ticket = Ticket.Reserve(
                        EntityId<Ticket>.New(), prices[seat.Id],
                        order.Id, session.Id, seat.Id,
                        seatTypeNames.GetValueOrDefault(seat.SeatTypeId));
                    var b = breakdowns[seat.Id];
                    ticket.SetPricingBreakdown(b.BasePrice, b.FormatSurcharge, b.EventSurcharge, standardPriceSnapshot, b.PricingVersion);
                    return ticket;
                }).ToList();
                context.Orders.Add(order);
                context.Tickets.AddRange(tickets);
                await context.SaveChangesAsync(ct);
                
                if (transaction is not null) await transaction.CommitAsync(ct);
                
                return Result.Success(order.Id.Value);
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres &&
                postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
                postgres.ConstraintName == "ix_tickets_session_id_seat_id")
            {
                if (transaction is not null) await transaction.RollbackAsync(ct);
                return Result.Failure<Guid>(new Error("Order.SeatsSold", "Seats already sold."));
            }
            catch (InvalidOperationException exception) when (exception.InnerException is PostgresException postgres &&
                postgres.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                if (transaction is not null) await transaction.RollbackAsync(ct);
                return Result.Failure<Guid>(new Error("Order.SeatsUnavailable", "Seats are being reserved."));
            }
            catch (Exception)
            {
                if (transaction is not null) await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }
}
