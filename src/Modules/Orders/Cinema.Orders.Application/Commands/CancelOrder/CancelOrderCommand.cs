using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using Cinema.Application.Orders.Services;
using System.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Commands.CancelOrder;

public record CancelOrderCommand(Guid OrderId) : IRequest<Result>
{
    public bool PendingOnly { get; init; }
}

public class CancelOrderCommandHandler(
    IApplicationDbContext context,
    ICurrentUserService currentUser,
    IPaidOrderCancellation? paidCancellation = null,
    IPostCommitDomainEventDispatcher? postCommitDispatcher = null,
    ICinemaAccessService? cinemaAccess = null)
    : IRequestHandler<CancelOrderCommand, Result>
{
    public async Task<Result> Handle(CancelOrderCommand request, CancellationToken ct)
    {
        var orderId = new EntityId<Order>(request.OrderId);
        Guid? currentUserId = currentUser.UserId;
        bool isAdmin = currentUser.IsInRole(Roles.Admin);
        bool isSupport = currentUser.IsInRole(Roles.Support);
        bool isManager = currentUser.IsInRole(Roles.Manager);
        bool isStaffPrivileged = isAdmin || isSupport;

        if (currentUserId is null && !isAdmin)
            return Result.Failure(new Error("Auth.Required", "User not authenticated"));

        var order = await context.Orders
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order == null)
            return Result.Failure(new Error("Order.NotFound", "Order not found."));

        bool managerCinemaAllowed = false;
        if (!isStaffPrivileged && isManager && order.UserId != currentUserId)
        {
            var cinemaId = await context.Sessions.IgnoreQueryFilters()
                .Where(s => s.Id == order.SessionId)
                .Select(s => s.Hall!.CinemaId)
                .SingleOrDefaultAsync(ct);
            managerCinemaAllowed = cinemaAccess is not null
                && await cinemaAccess.CanAccessCinemaAsync(currentUserId, false, cinemaId, ct);
            if (!managerCinemaAllowed)
                return Result.Failure(new Error("Auth.ForbiddenCinema", "Manager is not assigned to this order's cinema."));
        }

        bool isAuthorizedStaff = isStaffPrivileged || managerCinemaAllowed;
        if (order.UserId != currentUserId && !isAuthorizedStaff)
            return Result.Failure(new Error("Order.NotFound", "Order not found."));

        if (request.PendingOnly && order.Status != OrderStatus.Pending)
            return Result.Failure(new Error("Order.InvalidState", "Only a pending reservation can be cancelled here."));

        if (paidCancellation is not null && order.Status is OrderStatus.Paid or OrderStatus.Cancelled)
            return await paidCancellation.CancelAsync(request.OrderId, currentUserId, isAuthorizedStaff, ct);

        if (order.GoldPaymentOutcomeUnknown)
            return Result.Failure(new Error("Order.PaymentReconciliationRequired", "Resolve the unknown payment outcome before cancellation."));

        if (order.GoldCheckoutState is GoldCheckoutState.UsePending or GoldCheckoutState.Consumed or GoldCheckoutState.CompensationPending)
            return Result.Failure(new Error("Order.GoldRecoveryRequired", "GOLD checkout compensation must finish before cancellation."));

        if (order.Status is OrderStatus.Cancelled or OrderStatus.Failed or OrderStatus.Expired)
            return Result.Failure(new Error("Order.AlreadyCancelled", "Order is already cancelled."));

        if (order.Status is OrderStatus.PaymentProcessing or OrderStatus.PaymentOutcomeUnknown)
            return Result.Failure(new Error("Order.InvalidState", "Payment outcome requires reconciliation before cancellation."));

        List<Ticket> tickets = await context.Tickets
            .IgnoreQueryFilters()
            .Where(t => t.OrderId == order.Id)
            .ToListAsync(ct);

        if (tickets.Count == 0)
            return Result.Failure(new Error("Order.InvalidState", "Order has no tickets to cancel."));

        TicketStatus expectedTicketStatus = order.Status == OrderStatus.Pending ? TicketStatus.Reserved : TicketStatus.Valid;
        if (tickets.Any(ticket => ticket.TicketStatus != expectedTicketStatus || ticket.SessionId != order.SessionId))
            return Result.Failure(new Error("Order.InvalidState", "Order tickets require reconciliation before cancellation."));

        if (order.Status == OrderStatus.Paid && order.PaidAmount > 0 &&
            string.IsNullOrEmpty(order.PaymentTransactionId))
            return Result.Failure(new Error("Order.InvalidState", "Paid order has no payment transaction to refund."));

        if (!isAuthorizedStaff)
        {
            DateTime? sessionStart = await context.Sessions.IgnoreQueryFilters()
                .Where(session => session.Id == order.SessionId)
                .Select(session => (DateTime?)session.StartTime)
                .SingleOrDefaultAsync(ct);
            if (sessionStart is null)
                return Result.Failure(new Error("Order.InvalidState", "Order session is unavailable."));
            if (sessionStart <= DateTime.UtcNow.AddMinutes(10))
            {
                return Result.Failure(new Error("Order.TooLate", "Cancellation is only allowed up to 10 minutes before the session starts."));
            }
        }

        if (order.Status == OrderStatus.Paid)
            return paidCancellation is null
                ? Result.Failure(new Error("Order.CancellationRecoveryUnavailable", "Paid cancellation requires a durable execution scope."))
                : await paidCancellation.CancelAsync(request.OrderId, currentUserId, isAuthorizedStaff, ct);

        if (order.Status == OrderStatus.Pending && context.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory")
        {
            Result cancellation = await new CheckoutExecutionStrategy(context).ExecuteAsync(async () =>
            {
                await using var transaction = await context.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                int claimed = await context.Orders
                    .Where(candidate => candidate.Id == orderId && candidate.Status == OrderStatus.Pending)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.Status, OrderStatus.Cancelled), ct);
                if (claimed == 0)
                {
                    await transaction.RollbackAsync(ct);
                    return Result.Failure(new Error("Order.InvalidState", "Order state changed during cancellation."));
                }

                order.MarkAsCancelled();
                foreach (Ticket ticket in tickets)
                    ticket.ReleaseReservation(order);
                await context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Result.Success();
            });
            if (cancellation.IsFailure)
                return cancellation;

            // Commit and transaction disposal finish before any external dispatch.
            if (postCommitDispatcher is not null)
                await postCommitDispatcher.DispatchAfterCommitAsync(ct);
            return cancellation;
        }

        order.MarkAsCancelled();
        foreach (Ticket ticket in tickets)
        {
            if (expectedTicketStatus == TicketStatus.Reserved)
                ticket.ReleaseReservation(order);
            else
                ticket.MarkAsRefunded();
        }

        await context.SaveChangesAsync(ct);

        return Result.Success();
    }

}
