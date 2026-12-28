using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinema.Infrastructure.Services;

/// <summary>
/// Controlled per-order bulk refund coordinator for cinema-initiated cancellations & emergency interruptions (S5 #29–31 / T036).
/// Processes each order independently so partial failures or Unknown payments never block other customers' refunds.
/// Re-running after a crash or failure is strictly idempotent via PaidOrderCancellation single ownership.
/// </summary>
public sealed class SessionBulkRefundService(
    IServiceScopeFactory scopes,
    IPaidOrderCancellation paidOrderCancellation,
    TimeProvider? timeProvider = null) : ISessionBulkRefundService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<SessionBulkRefundReport> ProcessCancelledSessionAsync(
        Guid sessionId,
        Guid actorUserId,
        CancellationToken ct)
    {
        var sid = new EntityId<Session>(sessionId);
        List<(Guid OrderId, OrderStatus Status)> orders;

        await using (var readScope = scopes.CreateAsyncScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var session = await db.Sessions.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == sid, ct);
            if (session is null || session.Status != SessionStatus.Cancelled)
                throw new InvalidOperationException("Bulk refund requires a Cancelled session.");

            orders = await db.Orders.AsNoTracking()
                .Where(o => o.SessionId == sid)
                .OrderBy(o => o.BookingDate)
                .ThenBy(o => o.Id)
                .Select(o => new ValueTuple<Guid, OrderStatus>(o.Id.Value, o.Status))
                .ToListAsync(ct);
        }

        int pendingCancelled = 0;
        int paidRefunded = 0;
        int alreadyTerminal = 0;
        var reconciliationRequired = new List<Guid>();
        var failed = new Dictionary<Guid, string>();

        foreach (var (orderId, status) in orders)
        {
            ct.ThrowIfCancellationRequested();
            switch (status)
            {
                case OrderStatus.Cancelled:
                case OrderStatus.Expired:
                case OrderStatus.Failed:
                    alreadyTerminal++;
                    break;

                case OrderStatus.PaymentProcessing:
                case OrderStatus.PaymentOutcomeUnknown:
                    // Never issue a blind refund for unsettled/unknown payments — keep protected for reconciliation.
                    reconciliationRequired.Add(orderId);
                    break;

                case OrderStatus.Pending:
                    try
                    {
                        await CancelPendingOrderAsync(orderId, ct);
                        pendingCancelled++;
                    }
                    catch (Exception ex)
                    {
                        failed[orderId] = ex.Message;
                    }
                    break;

                case OrderStatus.Paid:
                    try
                    {
                        var res = await paidOrderCancellation.CancelForSessionIncidentAsync(
                            orderId, actorUserId, allowUsedTickets: true, ct);
                        if (res.IsSuccess)
                            paidRefunded++;
                        else if (res.Error.Code == "Order.AlreadyCancelled")
                            alreadyTerminal++;
                        else if (res.Error.Code.Contains("Reconciliation", StringComparison.OrdinalIgnoreCase))
                            reconciliationRequired.Add(orderId);
                        else
                            failed[orderId] = $"{res.Error.Code}: {res.Error.Description}";
                    }
                    catch (Exception ex)
                    {
                        failed[orderId] = ex.Message;
                    }
                    break;
            }
        }

        return new SessionBulkRefundReport(
            sessionId,
            orders.Count,
            pendingCancelled,
            paidRefunded,
            alreadyTerminal,
            reconciliationRequired,
            failed);
    }

    /// <summary>
    /// S5 #26–27: Session is SoldOut iff serviceable seats > 0 AND all serviceable seats are sold (Valid or Used).
    /// Temporary locks and Reserved bookings never trigger SoldOut.
    /// </summary>
    public async Task<bool> RefreshSoldOutStatusAsync(Guid sessionId, CancellationToken ct)
    {
        var sid = new EntityId<Session>(sessionId);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var session = await db.Sessions.IgnoreQueryFilters().SingleOrDefaultAsync(s => s.Id == sid, ct);
        if (session is null || session.Status is SessionStatus.Cancelled or SessionStatus.Ended or SessionStatus.InProgress or SessionStatus.Interrupted)
            return false;

        var serviceableSeatIds = await db.Seats.AsNoTracking()
            .Where(s => s.HallId == session.HallId && s.Status == SeatStatus.Active)
            .Select(s => s.Id)
            .ToListAsync(ct);

        if (serviceableSeatIds.Count == 0)
            return false;

        var soldCount = await db.Tickets.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.SessionId == sid &&
                        serviceableSeatIds.Contains(t.SeatId) &&
                        (t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Used))
            .Select(t => t.SeatId)
            .Distinct()
            .CountAsync(ct);

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        if (soldCount >= serviceableSeatIds.Count)
        {
            if (session.Status != SessionStatus.SoldOut)
            {
                session.MarkSoldOut();
                await db.SaveChangesAsync(ct);
            }
            return true;
        }

        if (session.Status == SessionStatus.SoldOut && nowUtc < session.StartTime)
        {
            session.ReopenSalesIfBeforeStart(nowUtc);
            await db.SaveChangesAsync(ct);
        }

        return false;
    }

    private async Task CancelPendingOrderAsync(Guid orderId, CancellationToken ct)
    {
        var oid = new EntityId<Order>(orderId);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == oid, ct);
        if (order is null || order.Status != OrderStatus.Pending) return;

        order.MarkAsCancelled();
        var tickets = await db.Tickets.IgnoreQueryFilters()
            .Where(t => t.OrderId == oid && t.TicketStatus == TicketStatus.Reserved)
            .ToListAsync(ct);
        foreach (var ticket in tickets)
            ticket.ReleaseReservation(order);

        await db.SaveChangesAsync(ct);
    }
}
