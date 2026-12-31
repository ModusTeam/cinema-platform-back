using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.AdminLoyalty.Commands;

public sealed record CompensateGoldLossCommand(
    string CompensationId,
    Guid UserId,
    Guid OrderId,
    string AdminId,
    int Points,
    string Reason) : IRequest<AdminGoldCompensationDto>;

public sealed class CompensateGoldLossCommandHandler(
    IApplicationDbContext context,
    IAdminLoyaltyService adminLoyaltyService,
    IStaffAuditService? auditService = null)
    : IRequestHandler<CompensateGoldLossCommand, AdminGoldCompensationDto>
{
    public async Task<AdminGoldCompensationDto> Handle(CompensateGoldLossCommand request, CancellationToken ct)
    {
        if (!Guid.TryParse(request.AdminId, out var actorId) || actorId == Guid.Empty)
            throw new ArgumentException("A valid staff ID is required.", nameof(request));

        if (string.IsNullOrWhiteSpace(request.CompensationId) || request.CompensationId.Length > 128)
            throw new ArgumentException("CompensationId is required (1-128 chars).");
        if (request.Points <= 0)
            throw new ArgumentException("Compensation points must be positive.");
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Compensation reason is required.");

        // D8: require durable proof of GOLD loss/reconciliation on the target user's order.
        var order = await context.Orders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(request.OrderId) && o.UserId == request.UserId, ct);
        if (order is null)
            throw new KeyNotFoundException("Order not found for user.");

        bool hasGoldLossEvidence = order.Status == OrderStatus.Failed
            && order.GoldCheckoutState == GoldCheckoutState.Compensated
            && order.GoldUseConfirmed && !order.GoldPaymentOutcomeUnknown
            && await context.CheckoutAttempts.AsNoTracking()
                .AnyAsync(a => a.OrderId == order.Id && a.ApplyGoldUpgrade && a.IssuanceBlocked
                    && a.PaymentState == CheckoutPaymentState.TechnicalRefunded, ct);

        if (!hasGoldLossEvidence)
            throw new InvalidOperationException("Order has no confirmed technical GOLD loss for manual compensation.");

        if (order.GoldTicketId is not Guid ticketId)
            throw new InvalidOperationException("Missing original GOLD ticket.");

        // Historical loss evidence survives hall deactivation. The owning order was verified above.
        var ticket = await context.Tickets.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(t =>
            t.Id == new EntityId<Ticket>(ticketId) && t.OrderId == order.Id && t.SessionId == order.SessionId, ct);
        if (ticket is not { TicketStatus: TicketStatus.Released, UsedAtUtc: null,
                SeatClassSnapshot: "Premium" or "VIP", PricingVersionSnapshot: > 0,
                BasePriceSnapshot: > 0, FormatSurchargeSnapshot: >= 0, EventSurchargeSnapshot: >= 0,
                StandardPriceSnapshot: > 0 } ||
            ticket.BasePriceSnapshot + ticket.FormatSurchargeSnapshot + ticket.EventSurchargeSnapshot != order.GoldOriginalTicketPrice ||
            order.GoldOriginalTicketPrice - ticket.StandardPriceSnapshot != request.Points)
            throw new InvalidOperationException("Reconcile the original GOLD discount before compensation.");

        var result = await adminLoyaltyService.CompensateGoldLossAsync(
            request.CompensationId.Trim(),
            request.UserId,
            request.OrderId,
            request.AdminId,
            request.Points,
            request.Reason.Trim(),
            ct);

        if (auditService is not null)
        {
            await auditService.RecordAsync(
                actorId,
                "GOLD_MANUAL_COMPENSATION",
                "Order",
                request.OrderId.ToString(),
                new { request.CompensationId, request.UserId, request.Points, request.Reason, result.Balance },
                ct);
        }

        return result;
    }
}
