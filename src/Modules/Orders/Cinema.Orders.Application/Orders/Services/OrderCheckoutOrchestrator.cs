using System.Text.Json;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Payments;
using Cinema.Application.Common.Settings;
using Cinema.Application.Common.Utils;
using Cinema.Application.Orders.IntegrationEvents;
using Cinema.Application.Orders.Queries.CalculateCheckoutPreview;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using Cinema.Orders.Domain.Policies;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Application.Orders.Services;

public class OrderCheckoutOrchestrator(
    IApplicationDbContext context,
    ILoyaltyService loyaltyService,
    IPaymentProviderAdapter paymentProvider,
    ISeatLockingService seatLockingService,
    IGoldUpgradePricingService goldUpgradePricingService,
    IPublishEndpoint publishEndpoint,
    ILogger<OrderCheckoutOrchestrator> logger,
    TimeProvider? timeProvider = null,
    CheckoutPolicyOptions? policyOptions = null) : IOrderCheckoutOrchestrator
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly CheckoutPolicyOptions _policy = policyOptions ?? new CheckoutPolicyOptions();
    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;

    private const string UnknownPaymentOutcomeCode = "payment_outcome_unknown";
    private const string UnknownDebitOutcomeCode = "debit_outcome_unknown";
    private const string ChargeCurrency = "UAH";

    public Task<Result<Guid>> ProcessCheckoutAsync(
        Guid userId, Guid orderId, bool applyGoldUpgrade, bool useLoyaltyPoints,
        string paymentToken, CancellationToken ct, Guid? quoteId = null, string? idempotencyKey = null)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => ProcessCheckoutLockedAsync(
            userId, orderId, applyGoldUpgrade, useLoyaltyPoints, paymentToken, quoteId, idempotencyKey, ct));

    public Task<Result<Guid>> ProcessCheckoutAsync(
        Guid userId,
        Guid sessionId,
        List<Guid> seatIds,
        Guid orderId,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        string paymentToken,
        CancellationToken ct,
        Guid? quoteId = null,
        string? idempotencyKey = null)
        => ProcessCheckoutAsync(userId, orderId, applyGoldUpgrade, useLoyaltyPoints, paymentToken, ct, quoteId, idempotencyKey);

    private async Task<Result<Guid>> ProcessCheckoutLockedAsync(
        Guid userId, Guid orderId,
        bool applyGoldUpgrade, bool useLoyaltyPoints, string paymentToken,
        Guid? quoteId, string? idempotencyKey, CancellationToken ct)
    {
        await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
        if (!checkoutLock.IsAcquired)
            return Result.Failure<Guid>(new Error("Order.CheckoutInProgress", "Checkout or recovery is already in progress."));

        using CancellationTokenSource checkoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
        ct = checkoutCancellation.Token;
        Order? existing = await context.Orders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId) && o.UserId == userId, ct);
        if (existing is null)
            return Result.Failure<Guid>(new Error("Order.NotFound", "Order not found or unauthorized."));

        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            var priorAttempt = await context.CheckoutAttempts.AsNoTracking()
                .SingleOrDefaultAsync(a => a.UserId == userId && a.IdempotencyKey == idempotencyKey, ct);
            if (priorAttempt is not null)
            {
                if (priorAttempt.OrderId.Value != orderId ||
                    priorAttempt.ApplyGoldUpgrade != applyGoldUpgrade ||
                    priorAttempt.UseLoyaltyPoints != useLoyaltyPoints ||
                    priorAttempt.QuoteId != quoteId)
                {
                    return Result.Failure<Guid>(new Error(
                        "Order.IdempotencyConflict",
                        "This checkout key was used with different parameters."));
                }

                if (priorAttempt.ClosedAt is not null)
                {
                    // A later successful attempt must not change this key's original outcome.
                    if (priorAttempt.FailureCode is string failure)
                    {
                        var preview = priorAttempt.FailurePreviewJson is string json
                            ? JsonSerializer.Deserialize<CheckoutPreviewDto>(json)
                            : null;
                        return Result.Failure<Guid>(new Error(failure,
                            priorAttempt.FailureDescription ?? "Checkout was not completed.", preview));
                    }
                    if (priorAttempt.PaymentState == CheckoutPaymentState.Succeeded && !priorAttempt.IssuanceBlocked)
                        return Result.Success(orderId);
                    return Result.Failure<Guid>(new Error("Order.InvalidState", "This checkout attempt is closed."));
                }

                if (priorAttempt.DebitState is CheckoutDebitState.Pending or CheckoutDebitState.Unknown)
                    return await ResumeUnknownDebitAsync(userId, orderId, paymentToken, checkoutLock, ct);
                return Result.Failure<Guid>(new Error("Order.CheckoutInProgress", "Checkout or recovery is already in progress."));
            }
        }

        if (await context.CheckoutAttempts.AsNoTracking()
                .AnyAsync(a => a.OrderId == existing.Id &&
                    (a.DebitState == CheckoutDebitState.Refunded || a.DebitState == CheckoutDebitState.ClosedWithoutDebit), ct))
        {
            return Result.Failure<Guid>(new Error(
                "Order.InvalidState",
                "Cannot charge an order whose loyalty debit was refunded or closed."));
        }

        var liveAttempt = await context.CheckoutAttempts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.OrderId == existing.Id && a.ClosedAt == null, ct);

        if (existing.Status is OrderStatus.PaymentProcessing or OrderStatus.PaymentOutcomeUnknown &&
            !NeedsGoldRecovery(existing.GoldCheckoutState) &&
            liveAttempt is null)
        {
            logger.LogWarning("Order {OrderId} requires manual reconciliation: no live checkout attempt", orderId);
            return Result.Failure<Guid>(new Error("Order.InvalidState", "Payment requires manual reconciliation."));
        }

        if (liveAttempt is not null &&
            liveAttempt.DebitState is CheckoutDebitState.Pending or CheckoutDebitState.Unknown)
        {
            return await ResumeUnknownDebitAsync(userId, orderId, paymentToken, checkoutLock, ct);
        }

        if (existing.Status == OrderStatus.PaymentOutcomeUnknown || existing.GoldPaymentOutcomeUnknown)
        {
            return Result.Failure<Guid>(new Error(
                "Order.PaymentReconciliationRequired",
                "Payment outcome is unknown; GOLD quota and reservation are retained until reconciliation."));
        }

        if (NeedsGoldRecovery(existing.GoldCheckoutState))
        {
            await RecoverGoldOrderAsync(orderId, ct);
            return Result.Failure<Guid>(new Error("Order.GoldRecoveryRequired", "Previous GOLD checkout failed; compensation is being reconciled."));
        }
        if (existing.GoldCheckoutState == GoldCheckoutState.Compensated)
            return Result.Failure<Guid>(new Error("Order.InvalidState", "Cannot reuse an unsuccessful GOLD checkout."));
        if (existing.GoldCheckoutState == GoldCheckoutState.Rejected && applyGoldUpgrade)
            return Result.Failure<Guid>(new Error("Order.GoldUpgradeDisallowed", "GOLD upgrade was rejected for this order; confirm checkout without GOLD."));

        try
        {
            return await ProcessCheckoutCoreAsync(userId, orderId,
                applyGoldUpgrade, useLoyaltyPoints, paymentToken, quoteId, idempotencyKey, checkoutLock, ct);
        }
        finally
        {
            if (applyGoldUpgrade && !checkoutLock.ConnectionLost.IsCancellationRequested)
            {
                // Request cancellation must not cancel compensation. The journal survives
                // this bounded attempt, including an abrupt process termination.
                using CancellationTokenSource recoveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(checkoutLock.ConnectionLost);
                recoveryTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await RecoverGoldOrderAsync(orderId, recoveryTimeout.Token);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "GOLD compensation remains pending for Order {OrderId}", orderId);
                }
            }
        }
    }

    private async Task<Result<Guid>> ProcessCheckoutCoreAsync(
        Guid userId, Guid orderId,
        bool applyGoldUpgrade, bool useLoyaltyPoints, string paymentToken,
        Guid? quoteId, string? idempotencyKey, CheckoutOrderLock checkoutLock, CancellationToken ct)
    {
        var order = await context.Orders
            .FirstOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId) && o.UserId == userId, ct);

        if (order == null)
        {
            return Result.Failure<Guid>(new Error("Order.NotFound", "Order not found or unauthorized."));
        }

        if (order.Status == OrderStatus.Paid)
        {
            logger.LogInformation("Idempotent request: Order {OrderId} is already paid.", orderId);
            return Result.Success(order.Id.Value);
        }

        if (order.Status != OrderStatus.Pending)
        {
            return Result.Failure<Guid>(new Error("Order.InvalidState", "Only pending orders can be checked out."));
        }

        var (attempt, tickets, claimError) = await ClaimPaymentAsync(order, applyGoldUpgrade, useLoyaltyPoints, idempotencyKey, quoteId, ct);
        if (attempt is null)
            return Result.Failure<Guid>(claimError ?? new Error("Order.InvalidState", "Order is already being processed."));

        Guid trustedSessionId = order.SessionId.Value;
        List<Guid> trustedSeatIds = tickets.Select(t => t.SeatId.Value).ToList();

        VerifiedQuotePricing? verifiedQuote = null;
        if (quoteId.HasValue)
        {
            var verification = await VerifyQuoteBeforeChargeAsync(
                userId, order, tickets, applyGoldUpgrade, useLoyaltyPoints, quoteId.Value, ct);
            if (verification.IsFailure)
            {
                await ResetUnchargedClaimAsync(order, attempt, ct, verification.Error);
                return Result.Failure<Guid>(verification.Error);
            }
            verifiedQuote = verification.Value;
        }

        if (applyGoldUpgrade && tickets.All(ticket => !ticket.IsGoldUpgraded))
        {
            var sessionWithPricing = await context.Sessions
                .Include(s => s.Pricing)
                .ThenInclude(p => p!.PricingItems)
                .Include(s => s.FormatTechnology)
                .Include(s => s.Hall)
                .ThenInclude(h => h!.Cinema)
                .FirstOrDefaultAsync(s => s.Id == new EntityId<Session>(trustedSessionId), ct);

            if (sessionWithPricing is null)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                var error = new Error("Session.NotFound", "Session not found.");
                await ResetUnchargedClaimAsync(order, attempt, ct, error);
                return Result.Failure<Guid>(error);
            }

            var goldUpgradeQuoteResult = verifiedQuote?.GoldQuote is not null
                ? Result.Success(verifiedQuote.GoldQuote)
                : await goldUpgradePricingService.CalculateAsync(
                    sessionWithPricing,
                    tickets
                        .Where(t => !t.IsGoldUpgraded)
                        .Select(t => new GoldUpgradeTicketPrice(t.SeatId.Value, t.PriceSnapshot, t.StandardPriceSnapshot))
                        .ToList(),
                    ct);

            if (goldUpgradeQuoteResult.IsFailure)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                await ResetUnchargedClaimAsync(order, attempt, ct, goldUpgradeQuoteResult.Error);
                return Result.Failure<Guid>(goldUpgradeQuoteResult.Error);
            }

            var goldUpgradeQuote = goldUpgradeQuoteResult.Value;
            if (!goldUpgradeQuote.IsApplied)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                var error = new Error("Order.NoEligibleTickets",
                    goldUpgradeQuote.Reason ?? "Select at least one premium or VIP seat to apply GOLD upgrade.");
                await ResetUnchargedClaimAsync(order, attempt, ct, error);
                return Result.Failure<Guid>(error);
            }


            // S4 #18-19: highest price difference with deterministic SeatId tie-break.
            Ticket? ticketToUpgrade = tickets
                .Where(t => !t.IsGoldUpgraded)
                .OrderByDescending(t => t.PriceSnapshot)
                .ThenBy(t => t.SeatId.Value)
                .FirstOrDefault();

            if (ticketToUpgrade is null)
                throw new DomainException("No tickets found to upgrade.");

            if (ticketToUpgrade.PriceSnapshot <= goldUpgradeQuote.BasePrice)
                throw new DomainException("No eligible ticket found for gold upgrade (ticket price is already less than or equal to standard price).");

            decimal priceDifference = ticketToUpgrade.PriceSnapshot - goldUpgradeQuote.BasePrice;
            if (priceDifference > order.TotalAmount)
                throw new DomainException("Gold discount must be positive and cannot exceed the order total.");

            order.BeginGoldCheckout(ticketToUpgrade.Id.Value, ticketToUpgrade.PriceSnapshot);
            await context.SaveChangesAsync(ct);
            var goldUpgradeResult = await loyaltyService.UseGoldUpgradeAsync(userId, orderId, ct);
            if (!goldUpgradeResult.Success)
            {
                order.RejectGoldUse();
                order.ResetPaymentBeforeCharge();
                CheckoutPreviewDto? updatedNoGoldQuote = null;
                var now = DateTime.UtcNow;
                if (now < sessionWithPricing.StartTime && now < order.BookingDate.AddMinutes(15))
                {
                    updatedNoGoldQuote = await TryBuildFreshQuoteForOrderAsync(
                        order, applyGoldUpgrade: false, useLoyaltyPoints, ct);
                }
                else
                {
                    await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                }
                var error = new Error("Order.GoldUpgradeFailed", $"Gold upgrade failed: {goldUpgradeResult.Error}", updatedNoGoldQuote);
                await CloseUnchargedAsync(order, attempt, error, ct);
                return Result.Failure<Guid>(error);
            }
            order.ConfirmGoldUse();
            order.ApplyGoldDiscount(priceDifference);
            ticketToUpgrade.ApplyGoldUpgrade(goldUpgradeQuote.BasePrice);
            await context.SaveChangesAsync(ct);
            logger.LogInformation("Applied Gold Upgrade to order {OrderId} for user {UserId}", orderId, userId);
        }

        decimal orderAmount = order.TotalAmount;

        int pointsToDeduct;
        decimal amountToPay;
        if (verifiedQuote is not null)
        {
            pointsToDeduct = verifiedQuote.PointsToDeduct;
            amountToPay = verifiedQuote.FinalAmountToPay;
        }
        else
        {
            var loyaltyDiscountResult = await ResolveLoyaltyDiscountAsync(userId, trustedSessionId, orderId, orderAmount, useLoyaltyPoints, ct);
            if (loyaltyDiscountResult.IsFailure)
            {
                await ResetUnchargedClaimAsync(order, attempt, ct, loyaltyDiscountResult.Error);
                return Result.Failure<Guid>(loyaltyDiscountResult.Error);
            }

            (pointsToDeduct, amountToPay) = loyaltyDiscountResult.Value;
        }

        const string chargeCurrency = ChargeCurrency;
        var paymentResult = await ProcessPaymentFlowAsync(order, attempt, amountToPay, chargeCurrency, paymentToken, pointsToDeduct, checkoutLock, ct);
        if (!paymentResult.IsSuccess)
        {
            if (paymentResult.FailureCode == UnknownDebitOutcomeCode)
            {
                return Result.Failure<Guid>(new Error("Loyalty.DebitOutcomeUnknown", "Loyalty points deduction outcome requires reconciliation."));
            }

            if (paymentResult.FailureCode == UnknownPaymentOutcomeCode)
            {
                order.MarkPaymentOutcomeUnknown();
                await context.SaveChangesAsync(CancellationToken.None);
                return Result.Failure<Guid>(new Error("Payment.OutcomeUnknown", "Payment outcome requires reconciliation."));
            }

            if (attempt.PaymentState == CheckoutPaymentState.Declined)
                return Result.Failure<Guid>(new Error(attempt.FailureCode ?? "Payment.Failed", attempt.FailureDescription ?? "Payment declined."));
            return await FailOrderAsync(orderId, attempt, paymentResult.ErrorMessage!, ct);
        }

        try
        {
            return await ConfirmOrderAsync(orderId, attempt, paymentResult.TransactionId!, chargeCurrency, userId, pointsToDeduct, ct);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Confirmation failed after payment for Order {OrderId}. Manual reconciliation required.", orderId);
            context.ClearChangeTracker();
            Order? persistedOrder = await context.Orders.SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId), CancellationToken.None);
            if (persistedOrder?.Status == OrderStatus.Paid && persistedOrder.PaymentTransactionId == paymentResult.TransactionId &&
                (persistedOrder.PaidAmount > 0 ? persistedOrder.PaidCurrency == chargeCurrency : persistedOrder.PaidCurrency is null))
                return Result.Success(orderId);
            if (persistedOrder?.Status == OrderStatus.PaymentProcessing && persistedOrder.CheckoutVersion == attempt.OwnerVersion)
            {
                persistedOrder.MarkPaymentOutcomeUnknown();
                await context.SaveChangesAsync(CancellationToken.None);
            }
            return Result.Failure<Guid>(new Error("Payment.OutcomeUnknown", "Payment outcome requires reconciliation."));
        }
    }

    private static bool NeedsGoldRecovery(GoldCheckoutState state) => state is
        GoldCheckoutState.UsePending or GoldCheckoutState.Consumed or GoldCheckoutState.CompensationPending;

    public Task RecoverGoldCheckoutsAsync(CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => RecoverGoldCheckoutsCoreAsync(ct));

    private async Task RecoverGoldCheckoutsCoreAsync(CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        List<Guid> orderIds = await context.Orders.AsNoTracking()
            .Where(o => (o.GoldCheckoutState == GoldCheckoutState.UsePending ||
                         o.GoldCheckoutState == GoldCheckoutState.Consumed ||
                         o.GoldCheckoutState == GoldCheckoutState.CompensationPending) &&
                        o.Status != OrderStatus.PaymentOutcomeUnknown &&
                        !o.GoldPaymentOutcomeUnknown &&
                        (o.GoldRecoveryAfter == null || o.GoldRecoveryAfter <= now))
            .OrderBy(o => o.GoldRecoveryAfter).Take(100).Select(o => o.Id.Value).ToListAsync(ct);
        foreach (Guid orderId in orderIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
                if (checkoutLock.IsAcquired)
                {
                    using CancellationTokenSource recoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
                    await RecoverGoldOrderAsync(orderId, recoveryCancellation.Token);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "GOLD recovery failed for Order {OrderId}; journal retained", orderId);
            }
        }
    }

    private async Task RecoverGoldOrderAsync(Guid orderId, CancellationToken ct)
    {
        // Reload the committed state: confirmation may have mutated tracked entities
        // before a failed SaveChanges. Never persist those mutations during cleanup.
        Order? order = await context.Orders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId), ct);
        // D8: Never release GOLD reservation when payment succeeded or outcome is unknown.
        if (order is null ||
            !NeedsGoldRecovery(order.GoldCheckoutState) ||
            order.Status is OrderStatus.Paid or OrderStatus.PaymentOutcomeUnknown ||
            order.GoldPaymentOutcomeUnknown)
            return;

        context.ClearChangeTracker();
        context.Orders.Attach(order);
        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(
            a => a.OrderId == order.Id && a.ClosedAt == null, ct);
        // Earlier GOLD checkouts may have only the existing GOLD journal.
        attempt?.TakeOver(order);
        order.RequestGoldCompensation();
        await context.SaveChangesAsync(ct);
        bool reservationExists = order.GoldUseConfirmed;
        if (!reservationExists)
        {
            // An interrupted Use may have committed. Replaying its identity settles
            // that ambiguity; it must never turn into a new order or monthly claim.
            var replay = await loyaltyService.UseGoldUpgradeAsync(order.UserId, orderId, ct);
            reservationExists = replay.Success;
            if (reservationExists)
            {
                order.ConfirmGoldUse();
                order.RequestGoldCompensation();
                await context.SaveChangesAsync(ct);
            }
        }
        if (reservationExists)
        {
            var rollback = await loyaltyService.RollbackGoldUpgradeAsync(order.UserId, orderId, ct);
            if (!rollback.Success)
            {
                logger.LogError("GOLD rollback pending for Order {OrderId}: {Error}", orderId, rollback.Error);
                return;
            }
        }

        Guid ticketId = order.GoldTicketId ?? throw new InvalidOperationException("GOLD journal has no ticket identity.");
        List<Ticket> tickets = await context.Tickets.IgnoreQueryFilters()
            .Where(t => t.OrderId == order.Id).ToListAsync(ct);
        Ticket upgraded = tickets.Single(t => t.Id == new EntityId<Ticket>(ticketId));
        upgraded.RestoreGoldUpgrade(order.GoldOriginalTicketPrice);
        order.CompleteGoldCompensation();
        if (order.Status == OrderStatus.Failed && attempt is not null &&
            attempt.DebitState is not (CheckoutDebitState.RefundPending or CheckoutDebitState.ReconciliationRequired))
        {
            attempt.Close(order, "Payment.Failed");
        }
        if (order.Status == OrderStatus.Failed)
        {
            foreach (Ticket ticket in tickets.Where(t => t.TicketStatus == TicketStatus.Reserved))
                ticket.ReleaseReservation(order);
        }
        // Ticket, order prices and completion marker commit atomically.
        await context.SaveChangesAsync(ct);
    }

    private async Task<(CheckoutAttempt? Attempt, List<Ticket> Tickets, Error? Error)> ClaimPaymentAsync(
        Order order, bool gold, bool points, string? idempotencyKey, Guid? quoteId, CancellationToken ct)
    {
        var graceMinutes = _policy.ValidatedGraceMinutes();
        var policyVersion = string.IsNullOrWhiteSpace(_policy.PolicyVersion)
            ? CheckoutGracePolicy.DefaultPolicyVersion
            : _policy.PolicyVersion;

        // Lock Session SHARE -> Order FOR UPDATE -> Tickets FOR UPDATE (unified D6 lock order).
        await using var transaction = context.Database.IsRelational()
            ? await context.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : null;
        if (transaction is not null)
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM sessions WHERE id = {order.SessionId.Value} FOR SHARE", ct);
            var locked = await context.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM orders
                WHERE id = {order.Id.Value} AND status = {(int)OrderStatus.Pending}
                  AND checkout_version = {order.CheckoutVersion} AND user_id = {order.UserId}
                  AND session_id = {order.SessionId.Value} AND total_amount = {order.TotalAmount}
                FOR UPDATE
                """).ToListAsync(ct);
            if (locked.Count == 0) return (null, [], null);
        }

        var session = await context.Sessions.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == order.SessionId, ct);
        var nowUtc = UtcNow();
        if (session is null || !CheckoutGracePolicy.CanStartPayment(session, nowUtc))
        {
            return (null, [], new Error("Session.Started", "Payment cannot start at or after session start time."));
        }

        var tickets = transaction is null
            ? await context.Tickets.IgnoreQueryFilters().Where(t => t.OrderId == order.Id).ToListAsync(ct)
            : await context.Tickets.FromSqlInterpolated(
                $"SELECT * FROM tickets WHERE order_id = {order.Id.Value} ORDER BY id FOR UPDATE")
                .IgnoreQueryFilters().ToListAsync(ct);
        if (tickets.Count == 0 || tickets.Any(t => t.SessionId != order.SessionId || t.TicketStatus != TicketStatus.Reserved))
            return (null, tickets, null);

        var attempt = CheckoutAttempt.Start(order, gold, points, idempotencyKey, quoteId, graceMinutes, policyVersion, nowUtc);
        context.CheckoutAttempts.Add(attempt);
        await context.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return (attempt, tickets, null);
    }

    private async Task ResetUnchargedClaimAsync(Order order, CheckoutAttempt attempt, CancellationToken ct, Error error)
    {
        order.ResetPaymentBeforeCharge();
        await CloseUnchargedAsync(order, attempt, error, ct);
    }

    private async Task CloseUnchargedAsync(Order order, CheckoutAttempt attempt, Error error, CancellationToken ct)
    {
        string? preview = error.Metadata is CheckoutPreviewDto dto ? JsonSerializer.Serialize(dto) : null;
        attempt.Close(order, error.Code, error.Description, preview);
        await context.SaveChangesAsync(ct);
    }

    private sealed record VerifiedQuotePricing(
        GoldUpgradePricingQuote? GoldQuote,
        int PointsToDeduct,
        decimal FinalAmountToPay);

    private async Task<Result<VerifiedQuotePricing>> VerifyQuoteBeforeChargeAsync(
        Guid userId,
        Order order,
        List<Ticket> tickets,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        Guid quoteId,
        CancellationToken ct)
    {
        var session = await context.Sessions
            .Include(s => s.Pricing)
            .ThenInclude(p => p!.PricingItems)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall)
            .ThenInclude(h => h!.Cinema)
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == order.SessionId, ct);
        if (session is null)
            return Result.Failure<VerifiedQuotePricing>(new Error("Session.NotFound", "Session not found."));

        var quote = await context.CheckoutQuotes.AsNoTracking()
            .SingleOrDefaultAsync(q => q.Id == quoteId && q.UserId == userId, ct);

        int? requestedPointsFromQuote = quote is not null && useLoyaltyPoints && quote.UseLoyaltyPoints
            ? quote.RequestedLoyaltyPoints
            : null;

        var evaluated = await EvaluateFreshQuoteAsync(userId, order, tickets, session, applyGoldUpgrade, useLoyaltyPoints, ct, requestedPointsFromQuote);
        if (evaluated.IsFailure)
            return Result.Failure<VerifiedQuotePricing>(evaluated.Error);

        var (freshQuote, freshPreview, goldQuote) = evaluated.Value;

        var canonicalSeats = tickets.Select(t => t.SeatId.Value).Order().ToList();
        var matches = quote is not null
            && quote.CanCheckout
            && quote.ExpiresAtUtc > DateTime.UtcNow
            && quote.PolicyVersion == CheckoutQuote.CurrentPolicyVersion
            && quote.Currency == ChargeCurrency
            && (!quote.OrderId.HasValue || quote.OrderId.Value == order.Id)
            && quote.SessionId == order.SessionId
            && quote.SeatIds.SequenceEqual(canonicalSeats)
            && quote.ApplyGoldUpgrade == applyGoldUpgrade
            && quote.UseLoyaltyPoints == useLoyaltyPoints
            && freshQuote.CanCheckout
            && quote.OriginalAmount == freshQuote.OriginalAmount
            && quote.GoldDiscountAmount == freshQuote.GoldDiscountAmount
            && quote.GoldSeatId == freshQuote.GoldSeatId
            && quote.AmountAfterGoldUpgrade == freshQuote.AmountAfterGoldUpgrade
            && quote.PointsToDeduct == freshQuote.PointsToDeduct
            && quote.PointsDiscountAmount == freshQuote.PointsDiscountAmount
            && quote.FinalAmountToPay == freshQuote.FinalAmountToPay;

        if (!matches)
        {
            context.CheckoutQuotes.Add(freshQuote);
            return Result.Failure<VerifiedQuotePricing>(new Error(
                "Order.QuoteChanged",
                "Checkout quote has changed. Please review and confirm the updated price.",
                freshPreview));
        }

        return Result.Success(new VerifiedQuotePricing(goldQuote, freshQuote.PointsToDeduct, freshQuote.FinalAmountToPay));
    }

    private async Task<CheckoutPreviewDto?> TryBuildFreshQuoteForOrderAsync(
        Order order, bool applyGoldUpgrade, bool useLoyaltyPoints, CancellationToken ct)
    {
        if (order.Status != OrderStatus.Pending) return null;
        var session = await context.Sessions
            .Include(s => s.Pricing)
            .ThenInclude(p => p!.PricingItems)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall)
            .ThenInclude(h => h!.Cinema)
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == order.SessionId, ct);
        if (session is null) return null;
        var tickets = await context.Tickets.AsNoTracking()
            .Where(t => t.OrderId == order.Id && t.TicketStatus == TicketStatus.Reserved)
            .ToListAsync(ct);
        if (tickets.Count == 0) return null;
        var evaluated = await EvaluateFreshQuoteAsync(order.UserId, order, tickets, session, applyGoldUpgrade, useLoyaltyPoints, ct);
        if (evaluated.IsFailure) return null;
        context.CheckoutQuotes.Add(evaluated.Value.Quote);
        return evaluated.Value.Preview;
    }

    private async Task<Result<(CheckoutQuote Quote, CheckoutPreviewDto Preview, GoldUpgradePricingQuote? GoldQuote)>> EvaluateFreshQuoteAsync(
        Guid userId,
        Order order,
        List<Ticket> tickets,
        Session session,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        CancellationToken ct,
        int? requestedLoyaltyPoints = null)
    {
        var originalAmount = tickets.Sum(t => t.PriceSnapshot);
        var ticketPrices = tickets.ToDictionary(t => t.SeatId.Value, t => t.PriceSnapshot);
        var warnings = new List<string>();
        GoldUpgradePricingQuote? appliedGoldQuote = null;
        CheckoutGoldUpgradePreviewDto goldPreview;

        if (!applyGoldUpgrade)
        {
            goldPreview = new CheckoutGoldUpgradePreviewDto(false, false, false, 0m, null, null, null, null, null);
        }
        else
        {
            LoyaltyProfileDto profile;
            try
            {
                profile = await loyaltyService.GetUserLoyaltyProfileAsync(userId, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Loyalty service unavailable while verifying GOLD quote for Order {OrderId}", order.Id.Value);
                return Result.Failure<(CheckoutQuote, CheckoutPreviewDto, GoldUpgradePricingQuote?)>(
                    new Error("Loyalty.Unavailable", "Loyalty service is currently unavailable."));
            }

            if (profile is null || !profile.GoldUpgradeAvailable)
            {
                var isGold = profile is not null && (
                    profile.Tier.Equals("GOLD", StringComparison.OrdinalIgnoreCase) ||
                    profile.Tier.Equals("TIER_GOLD", StringComparison.OrdinalIgnoreCase) ||
                    profile.Tier.Equals("TierGold", StringComparison.OrdinalIgnoreCase));
                var reasonCode = isGold
                    ? CheckoutPreviewReasonCodes.GoldUpgradeAlreadyUsedThisMonth
                    : CheckoutPreviewReasonCodes.GoldUpgradeRequiresGoldTier;
                var reason = isGold
                    ? "GOLD upgrade has already been used this month."
                    : "GOLD upgrade is available only for GOLD tier users.";
                warnings.Add(reason);
                goldPreview = new CheckoutGoldUpgradePreviewDto(true, false, false, 0m, null, null, null, reasonCode, reason);
            }
            else
            {
                var goldResult = await goldUpgradePricingService.CalculateAsync(
                    session,
                    tickets.Select(t => new GoldUpgradeTicketPrice(t.SeatId.Value, t.PriceSnapshot, t.StandardPriceSnapshot)).ToList(),
                    ct);
                if (goldResult.IsFailure)
                    return Result.Failure<(CheckoutQuote, CheckoutPreviewDto, GoldUpgradePricingQuote?)>(goldResult.Error);

                var goldQuote = goldResult.Value;
                if (!goldQuote.IsApplied || goldQuote.SeatId is null || goldQuote.PriceAfter is null)
                {
                    var reason = goldQuote.Reason ?? "No selected ticket can use GOLD upgrade.";
                    warnings.Add(reason);
                    goldPreview = new CheckoutGoldUpgradePreviewDto(
                        true, false, false, 0m, null, null, null,
                        CheckoutPreviewReasonCodes.GoldUpgradeNoEligibleTicket, reason);
                }
                else
                {
                    appliedGoldQuote = goldQuote;
                    ticketPrices[goldQuote.SeatId.Value] = goldQuote.PriceAfter.Value;
                    goldPreview = new CheckoutGoldUpgradePreviewDto(
                        true, true, true, goldQuote.DiscountAmount,
                        goldQuote.SeatId, goldQuote.PriceBefore, goldQuote.PriceAfter, null, null);
                }
            }
        }

        var amountAfterGold = ticketPrices.Values.Sum();
        CheckoutLoyaltyPointsPreviewDto pointsPreview;
        if (!useLoyaltyPoints)
        {
            pointsPreview = new CheckoutLoyaltyPointsPreviewDto(false, false, false, 0, 0m, amountAfterGold, null, null);
        }
        else if (!session.IsLoyaltyPaymentAllowed)
        {
            const string reason = "Loyalty points cannot be used for this session.";
            warnings.Add(reason);
            pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                true, false, false, 0, 0m, amountAfterGold,
                CheckoutPreviewReasonCodes.LoyaltyPointsNotAllowedForSession, reason);
        }
        else
        {
            try
            {
                var (isAllowed, maxPoints, maxAmountToPay) = await loyaltyService.CalculateDiscountAsync(userId, amountAfterGold, ct);
                if (!isAllowed || maxPoints <= 0)
                {
                    const string reason = "Not enough loyalty points to apply a discount.";
                    warnings.Add(reason);
                    pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                        true, false, false, 0, 0m, amountAfterGold,
                        CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance, reason);
                }
                else if (requestedLoyaltyPoints.HasValue)
                {
                    var minPoints = _policy.EffectiveMinimumLoyaltyPoints;
                    if (requestedLoyaltyPoints.Value < minPoints || requestedLoyaltyPoints.Value > maxPoints)
                    {
                        var reason = $"Selected points ({requestedLoyaltyPoints.Value}) must be between {minPoints} and {maxPoints}.";
                        warnings.Add(reason);
                        pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                            true, false, false, 0, 0m, amountAfterGold,
                            CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance, reason);
                    }
                    else
                    {
                        var chosen = requestedLoyaltyPoints.Value;
                        pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                            true, true, true, chosen, chosen, amountAfterGold - chosen, null, null);
                    }
                }
                else
                {
                    pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                        true, true, true, maxPoints, maxPoints, maxAmountToPay, null, null);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Loyalty service unavailable while verifying points quote for Order {OrderId}", order.Id.Value);
                return Result.Failure<(CheckoutQuote, CheckoutPreviewDto, GoldUpgradePricingQuote?)>(
                    new Error("Loyalty.Unavailable", "Loyalty service is currently unavailable."));
            }
        }

        var finalAmount = pointsPreview.Applied ? pointsPreview.AmountToPay : amountAfterGold;
        var canCheckout = (!applyGoldUpgrade || goldPreview.Applied) && (!useLoyaltyPoints || pointsPreview.Applied);
        var candidateExpiry = order.BookingDate.AddMinutes(15);
        var expiresAtUtc = candidateExpiry < session.StartTime ? candidateExpiry : session.StartTime;

        var freshQuote = CheckoutQuote.Create(
            userId,
            order.Id,
            order.SessionId,
            tickets.Select(t => t.SeatId.Value),
            applyGoldUpgrade,
            useLoyaltyPoints,
            ChargeCurrency,
            originalAmount,
            goldPreview.Applied ? goldPreview.DiscountAmount : 0m,
            goldPreview.Applied ? goldPreview.SeatId : null,
            amountAfterGold,
            pointsPreview.Applied ? pointsPreview.PointsToDeduct : 0,
            pointsPreview.Applied ? pointsPreview.DiscountAmount : 0m,
            finalAmount,
            canCheckout,
            expiresAtUtc);

        var seatIds = tickets.Select(t => t.SeatId).ToList();
        var seatTypesBySeat = await context.Seats.AsNoTracking()
            .Where(s => seatIds.Contains(s.Id))
            .Join(context.SeatTypes.AsNoTracking(), s => s.SeatTypeId, st => st.Id, (s, st) => new { s.Id, st.Name })
            .ToDictionaryAsync(x => x.Id.Value, x => x.Name, ct);

        var ticketDtos = tickets
            .Select(t => new CheckoutTicketPreviewDto(
                t.SeatId.Value,
                seatTypesBySeat.GetValueOrDefault(t.SeatId.Value, string.Empty),
                t.PriceSnapshot,
                ticketPrices[t.SeatId.Value],
                t.PriceSnapshot - ticketPrices[t.SeatId.Value],
                ticketPrices[t.SeatId.Value] < t.PriceSnapshot))
            .ToList();

        var preview = new CheckoutPreviewDto(
            ChargeCurrency,
            canCheckout,
            originalAmount,
            amountAfterGold,
            finalAmount,
            originalAmount - finalAmount,
            goldPreview,
            pointsPreview,
            ticketDtos,
            warnings,
            freshQuote.Id,
            order.Id.Value,
            freshQuote.PolicyVersion,
            freshQuote.ExpiresAtUtc);

        return Result.Success((freshQuote, preview, appliedGoldQuote));
    }

    private async Task<Result<(int PointsToDeduct, decimal AmountToPay)>> ResolveLoyaltyDiscountAsync(
        Guid userId, Guid sessionId, Guid orderId, decimal orderAmount, bool useLoyaltyPoints, CancellationToken ct)
    {
        if (!useLoyaltyPoints)
        {
            return Result.Success((0, orderAmount));
        }

        var isLoyaltyAllowed = await context.Sessions
            .Where(s => s.Id == new EntityId<Session>(sessionId))
            .Select(s => s.IsLoyaltyPaymentAllowed)
            .FirstOrDefaultAsync(ct);

        if (!isLoyaltyAllowed)
        {
            return Result.Failure<(int, decimal)>(new Error(
                "Order.LoyaltyNotAllowed",
                "Використання бонусних балів для цього сеансу недоступне."));
        }

        try
        {
            var (isAllowed, points, amount) = await loyaltyService.CalculateDiscountAsync(userId, orderAmount, ct);
            if (!isAllowed || points <= 0)
            {
                return Result.Failure<(int, decimal)>(new Error(
                    "Order.QuoteChanged",
                    "Requested loyalty points discount is unavailable."));
            }
            return Result.Success((points, amount));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Loyalty service unavailable while calculating discount for Order {OrderId}", orderId);
            return Result.Failure<(int, decimal)>(new Error(
                "Loyalty.Unavailable",
                "Loyalty service is currently unavailable. Please try again without loyalty points or retry later."));
        }
    }

    private async Task<PaymentResult> ProcessPaymentFlowAsync(
        Order order, CheckoutAttempt attempt, decimal amountToPay, string currency, string paymentToken, int pointsToDeduct, CheckoutOrderLock checkoutLock, CancellationToken ct)
    {
        Guid userId = order.UserId;
        Guid orderId = order.Id.Value;
        if (pointsToDeduct > 0)
        {
            if (attempt.ApplyGoldUpgrade && !order.GoldUseConfirmed)
            {
                return PaymentResult.Failure("GOLD reservation must be confirmed before deducting points.");
            }

            var deductResult = await DeductLoyaltyPointsAsync(order, attempt, userId, orderId, pointsToDeduct, amountToPay, currency, ct);
            if (!deductResult.IsSuccess)
            {
                return deductResult;
            }
        }

        return await ProcessPaymentAfterDebitAsync(order, attempt, amountToPay, currency, paymentToken, pointsToDeduct, checkoutLock, ct);
    }

    private async Task<bool> AuthorizeRewardAsync(Order order, CheckoutAttempt attempt, decimal cash, int points,
        string currency, string eventType, CancellationToken ct)
    {
        var request = new RewardPreparation(order.UserId, order.Id.Value, attempt.Id, order.SessionId.Value,
            cash, currency, points, eventType, attempt.ApplyGoldUpgrade);
        FrozenReward snapshot;
        try
        {
            snapshot = await loyaltyService.PrepareRewardAsync(request, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reward preparation unavailable for attempt {AttemptId}", attempt.Id);
            return false;
        }

        if (snapshot.SnapshotId == Guid.Empty || snapshot.State != "PREPARED" ||
            snapshot.StartDeadline != snapshot.FixedAt.AddMinutes(15) ||
            snapshot.StartDeadline <= UtcNow() || string.IsNullOrWhiteSpace(snapshot.PolicyVersion))
            return false;

        attempt.FreezeReward(order, snapshot.SnapshotId, JsonSerializer.Serialize(new { request, snapshot }));
        await context.SaveChangesAsync(ct);

        RewardDecision decision;
        try
        {
            decision = await loyaltyService.TransitionRewardAsync(
                new RewardTransition(order.UserId, order.Id.Value, attempt.Id, snapshot.SnapshotId, "START"), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reward start unconfirmed for attempt {AttemptId}", attempt.Id);
            return false;
        }
        if (decision.SnapshotId != snapshot.SnapshotId || decision.State != "STARTED" ||
            decision.StartedAt is not DateTime started || started < snapshot.FixedAt || started >= snapshot.StartDeadline)
            return false;
        attempt.StartReward(order, started);
        return true;
    }

    private async Task<PaymentResult> ProcessPaymentAfterDebitAsync(
        Order order, CheckoutAttempt attempt, decimal amountToPay, string currency, string paymentToken, int pointsToDeduct, CheckoutOrderLock checkoutLock, CancellationToken ct)
    {
        Guid userId = order.UserId;
        Guid orderId = order.Id.Value;
        if (attempt.DebitState is CheckoutDebitState.Refunded or CheckoutDebitState.ClosedWithoutDebit)
        {
            return PaymentResult.Failure("Cannot charge an order whose loyalty debit was refunded or closed.");
        }

        await checkoutLock.EnsureHeldAsync(ct);
        var session = await context.Sessions.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == order.SessionId, ct);
        if (_policy.PrepareRewardSnapshots && session is not null && CheckoutGracePolicy.CanStartPayment(session, UtcNow()))
        {
            bool authorized = UtcNow() < order.BookingDate.AddMinutes(15) &&
                await AuthorizeRewardAsync(order, attempt, amountToPay, pointsToDeduct, currency, session.EventType, ct);
            if (!authorized)
            {
                await RecordDeclineAsync(order, attempt, "Reward conditions unavailable.", ct, rewardUnavailable: true);
                return PaymentResult.Failure("Reward conditions unavailable.");
            }
            await checkoutLock.EnsureHeldAsync(ct);
            var current = await context.Sessions.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == order.SessionId, ct);
            if (current is null || current.EventType != session.EventType || UtcNow() >= order.BookingDate.AddMinutes(15) ||
                !await context.Tickets.IgnoreQueryFilters().AnyAsync(t => t.OrderId == order.Id && t.TicketStatus == TicketStatus.Reserved, ct) ||
                await context.Tickets.IgnoreQueryFilters().AnyAsync(t => t.OrderId == order.Id && t.TicketStatus != TicketStatus.Reserved, ct))
                session = null;
            else
                session = current;
        }
        var dispatchTime = UtcNow();
        if (session is null || !CheckoutGracePolicy.CanStartPayment(session, dispatchTime) ||
            (attempt.RewardSnapshotId.HasValue && dispatchTime >= order.BookingDate.AddMinutes(15)))
        {
            const string reason = "Session no longer accepts payment.";
            await RecordDeclineAsync(order, attempt, reason, ct);
            return PaymentResult.Failure(reason);
        }

        if (order.GoldCheckoutState == GoldCheckoutState.Consumed)
        {
            // A crash during charge must not free potentially paid seats.
            order.BeginGoldPayment();
        }
        attempt.BeginPaymentDispatch(order, $"payment-{attempt.Id:N}", amountToPay, currency, dispatchTime);
        if (amountToPay == 0m)
        {
            // A local settlement must never leave a dispatched payment awaiting external lookup.
            string reference = $"points-{attempt.Id:N}";
            attempt.ObservePaymentSucceeded(order, reference);
            await context.SaveChangesAsync(ct);
            return PaymentResult.Success(reference);
        }

        await context.SaveChangesAsync(ct);
        await checkoutLock.EnsureHeldAsync(ct);
        PaymentResult paymentResult;
        try
        {
            var response = await paymentProvider.CreatePaymentAsync(
                new CreatePaymentProviderRequest(attempt.Id, attempt.PaymentKey!, amountToPay, currency, paymentToken), ct);
            paymentResult = response.Status switch
            {
                PaymentProviderStatus.Succeeded when response.Amount == amountToPay &&
                    response.Currency == currency && !string.IsNullOrWhiteSpace(response.ProviderPaymentId)
                    => PaymentResult.Success(response.ProviderPaymentId),
                PaymentProviderStatus.Declined => PaymentResult.Failure(response.ErrorMessage ?? "Payment declined.",
                    response.ErrorCode ?? "payment_failed"),
                _ => PaymentResult.Failure("Payment outcome requires reconciliation", UnknownPaymentOutcomeCode)
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payment system crash for Order {OrderId}", orderId);
            paymentResult = PaymentResult.Failure("Payment outcome requires reconciliation", UnknownPaymentOutcomeCode);
        }

        if (paymentResult.IsSuccess && !string.IsNullOrWhiteSpace(paymentResult.TransactionId))
        {
            attempt.ObservePaymentSucceeded(order, paymentResult.TransactionId);
            await context.SaveChangesAsync(CancellationToken.None);
        }
        else if (paymentResult.FailureCode == UnknownPaymentOutcomeCode)
        {
            attempt.ObservePaymentUnknown(order);
            await context.SaveChangesAsync(CancellationToken.None);
        }
        else if (!paymentResult.IsSuccess)
        {
            await RecordDeclineAsync(order, attempt, paymentResult.ErrorMessage ?? "Payment declined", ct);
        }

        return paymentResult;
    }

    private async Task<PaymentResult> DeductLoyaltyPointsAsync(
        Order order, CheckoutAttempt attempt, Guid userId, Guid orderId, int pointsToDeduct, decimal amountToPay, string currency, CancellationToken ct)
    {
        string deductKey = DeterministicGuid.Create($"deduct-{orderId}").ToString();
        attempt.BeginDebit(order, pointsToDeduct, deductKey, amountToPay, currency);
        await context.SaveChangesAsync(ct);

        PointDebitOutcome outcome;
        try
        {
            var deductResult = await loyaltyService.DeductPointsAsync(userId, pointsToDeduct, orderId, deductKey, ct);
            outcome = PointDebitClassifier.Classify(deductResult.Success, deductResult.BalanceAfter, deductResult.Error);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            logger.LogError(ex, "Ambiguous DeductPoints response for Order {OrderId}", orderId);
            outcome = new PointDebitOutcome(PointDebitStatus.Unknown, 0, ex.Message);
        }

        if (outcome.Status == PointDebitStatus.Applied)
        {
            attempt.ConfirmDebitApplied(order);
            await context.SaveChangesAsync(ct);
            logger.LogInformation(
                "Deducted {Points} loyalty points for user {UserId}, Order {OrderId}. Balance after: {Balance}",
                pointsToDeduct, userId, orderId, outcome.BalanceAfter);
            return PaymentResult.Success(string.Empty);
        }

        if (outcome.Status == PointDebitStatus.Unknown)
        {
            logger.LogWarning(
                "DeductPoints outcome unknown for Order {OrderId}. Deferring charge and retaining reservation for reconciliation. Reason: {Error}",
                orderId, outcome.Error);
            attempt.MarkDebitUnknown(order);
            if (order.GoldCheckoutState == GoldCheckoutState.Consumed)
                order.BeginGoldPayment();
            order.MarkPaymentOutcomeUnknown();
            await context.SaveChangesAsync(CancellationToken.None);
            return PaymentResult.Failure("Loyalty points deduction outcome requires reconciliation.", UnknownDebitOutcomeCode);
        }

        attempt.MarkDebitRejected(order);
        await context.SaveChangesAsync(ct);
        logger.LogError(
            "Failed to deduct {Points} points for Order {OrderId}. Reason: {Error}",
            pointsToDeduct, orderId, outcome.Error);
        return PaymentResult.Failure($"Could not deduct loyalty points: {outcome.Error}");
    }

    private async Task<Result<Guid>> ResumeUnknownDebitAsync(
        Guid userId, Guid orderId, string paymentToken, CheckoutOrderLock checkoutLock, CancellationToken ct)
    {
        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId) && o.UserId == userId, ct);
        if (order is null)
            return Result.Failure<Guid>(new Error("Order.NotFound", "Order not found or unauthorized."));

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(a => a.OrderId == order.Id && a.ClosedAt == null, ct);
        if (attempt is null || attempt.DebitPoints is not > 0 || string.IsNullOrEmpty(attempt.DebitKey))
            return Result.Failure<Guid>(new Error("Order.InvalidState", "Checkout attempt cannot be reconciled automatically."));

        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        var resolution = await loyaltyService.ResolveCheckoutDebitAsync(
            userId, orderId, attempt.DebitPoints.Value, attempt.DebitKey, closeIfAbsent: false, ct);

        if (resolution.Status == CheckoutDebitResolutionStatus.Applied)
        {
            attempt.ConfirmDebitApplied(order);
            await context.SaveChangesAsync(ct);

            var amountToPay = attempt.AmountToPay ?? (order.TotalAmount - attempt.DebitPoints.Value);
            var currency = attempt.ChargeCurrency ?? ChargeCurrency;
            var paymentResult = await ProcessPaymentAfterDebitAsync(
                order, attempt, amountToPay, currency, paymentToken, attempt.DebitPoints.Value, checkoutLock, ct);

            if (!paymentResult.IsSuccess)
            {
                if (paymentResult.FailureCode == UnknownPaymentOutcomeCode)
                {
                    if (order.Status == OrderStatus.PaymentProcessing)
                        order.MarkPaymentOutcomeUnknown();
                    await context.SaveChangesAsync(CancellationToken.None);
                    return Result.Failure<Guid>(new Error("Payment.OutcomeUnknown", "Payment outcome requires reconciliation."));
                }

                if (attempt.PaymentState == CheckoutPaymentState.Declined)
                    return Result.Failure<Guid>(new Error(attempt.FailureCode ?? "Payment.Failed", attempt.FailureDescription ?? "Payment declined."));
                return await FailOrderAsync(orderId, attempt, paymentResult.ErrorMessage!, ct);
            }

            return await ConfirmOrderAsync(orderId, attempt, paymentResult.TransactionId!, currency, userId, attempt.DebitPoints.Value, ct);
        }

        if (resolution.Status == CheckoutDebitResolutionStatus.ClosedWithoutDebit)
        {
            attempt.MarkDebitClosedWithoutDebit(order);
            order.ResolveGoldPayment();
            await FailOrderAsync(orderId, attempt, "Checkout debit was closed without deducting points.", ct);
            return Result.Failure<Guid>(new Error("Loyalty.DebitClosed", "Checkout debit was closed without deducting points."));
        }

        if (resolution.Status == CheckoutDebitResolutionStatus.Conflict)
            attempt.MarkDebitReconciliationRequired(order);
        else
            attempt.MarkDebitUnknown(order);
        if (order.Status == OrderStatus.PaymentProcessing)
            order.MarkPaymentOutcomeUnknown();
        await context.SaveChangesAsync(CancellationToken.None);
        return Result.Failure<Guid>(new Error("Loyalty.DebitOutcomeUnknown", "Loyalty points deduction outcome requires reconciliation."));
    }

    public Task<Result<Guid>> CancelUncertainDebitAsync(Guid userId, Guid orderId, CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => CancelUncertainDebitLockedAsync(userId, orderId, ct));

    private async Task<Result<Guid>> CancelUncertainDebitLockedAsync(Guid userId, Guid orderId, CancellationToken ct)
    {
        await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
        if (!checkoutLock.IsAcquired)
            return Result.Failure<Guid>(new Error("Order.CheckoutInProgress", "Checkout or recovery is already in progress."));

        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId) && o.UserId == userId, ct);
        if (order is null)
            return Result.Failure<Guid>(new Error("Order.NotFound", "Order not found or unauthorized."));

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(a => a.OrderId == order.Id && a.ClosedAt == null, ct);
        if (attempt is null || attempt.DebitPoints is not > 0 || string.IsNullOrEmpty(attempt.DebitKey) ||
            attempt.PaymentState != CheckoutPaymentState.None ||
            attempt.DebitState is not (CheckoutDebitState.Unknown or CheckoutDebitState.Pending))
            return Result.Failure<Guid>(new Error("Order.InvalidState", "No uncertain loyalty debit to cancel."));

        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        var resolution = await loyaltyService.ResolveCheckoutDebitAsync(
            userId, orderId, attempt.DebitPoints.Value, attempt.DebitKey, closeIfAbsent: true, ct);

        if (resolution.Status == CheckoutDebitResolutionStatus.ClosedWithoutDebit)
        {
            attempt.MarkDebitClosedWithoutDebit(order);
            order.ResolveGoldPayment();
            await FailOrderAsync(orderId, attempt, "Order cancelled after closing absent debit.", ct);
            return Result.Success(orderId);
        }

        if (resolution.Status == CheckoutDebitResolutionStatus.Applied)
        {
            attempt.ConfirmDebitApplied(order);
            var refunded = await CompensateLoyaltyPointsAsync(order, attempt, userId, orderId, attempt.DebitPoints.Value, ct);
            if (!refunded)
                return Result.Failure<Guid>(new Error("Loyalty.RefundPending", "Loyalty debit refund is pending recovery."));

            return Result.Success(orderId);
        }

        attempt.MarkDebitReconciliationRequired(order);
        await context.SaveChangesAsync(CancellationToken.None);
        return Result.Failure<Guid>(new Error("Loyalty.DebitOutcomeUnknown", "Loyalty points deduction outcome requires manual reconciliation."));
    }

    public Task ReconcileWebhookAsync(NormalizedPaymentWebhookEvent notification, CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(async () =>
        {
            bool refund = notification.OperationType == PaymentWebhookOperationType.Refund;
            if (!Enum.IsDefined(notification.OperationType) || string.IsNullOrWhiteSpace(notification.IdempotencyKey))
                return;
            var matching = context.CheckoutAttempts.AsNoTracking()
                .Where(a => a.ClosedAt == null && a.AmountToPay == notification.Amount &&
                    a.ChargeCurrency == notification.Currency);
            matching = refund
                ? matching.Where(a => a.TechnicalRefundKey == notification.IdempotencyKey &&
                    a.PaymentState == CheckoutPaymentState.TechnicalRefundPending &&
                    (a.ProviderRefundId == null || a.ProviderRefundId == notification.ProviderReference))
                : matching.Where(a => a.PaymentKey == notification.IdempotencyKey &&
                    !a.IssuanceBlocked && (a.ProviderPaymentId == null || a.ProviderPaymentId == notification.ProviderReference));
            var match = await matching.SingleOrDefaultAsync(ct);
            if (match is null) return;

            var orderId = match.OrderId.Value;
            await using var checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
            if (!checkoutLock.IsAcquired) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
            if (!await matching.AnyAsync(a => a.Id == match.Id, linked.Token)) return;
            if (refund)
                await RecoverTechnicalRefundForOrderAsync(orderId, linked.Token);
            else
                await RecoverPendingPaymentForOrderAsync(orderId, linked.Token);
        });

    public Task RecoverPendingPaymentsAsync(CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => RecoverPendingPaymentsCoreAsync(ct));

    private async Task RecoverPendingPaymentsCoreAsync(CancellationToken ct)
    {
        var now = UtcNow();
        List<Guid> orderIds = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.ClosedAt == null &&
                        !a.IssuanceBlocked && (a.NextRecoveryAtUtc == null || a.NextRecoveryAtUtc <= now) &&
                        (a.PaymentState == CheckoutPaymentState.Dispatched ||
                         a.PaymentState == CheckoutPaymentState.Unknown ||
                         a.PaymentState == CheckoutPaymentState.Succeeded))
            .OrderBy(a => a.NextRecoveryAtUtc ?? a.CreatedAt).ThenBy(a => a.Id)
            .Take(100)
            .Select(a => a.OrderId.Value)
            .ToListAsync(ct);

        foreach (Guid orderId in orderIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
                if (!checkoutLock.IsAcquired) continue;
                using CancellationTokenSource recoveryCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
                await RecoverPendingPaymentForOrderAsync(orderId, recoveryCancellation.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Payment evidence recovery failed for Order {OrderId}", orderId);
            }
        }
    }

    private async Task RecoverPendingPaymentForOrderAsync(Guid orderId, CancellationToken ct)
    {
        var orderEntityId = new EntityId<Order>(orderId);
        context.ClearChangeTracker();
        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == orderEntityId, ct);
        if (order is null) return;

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(
            a => a.OrderId == order.Id && a.ClosedAt == null, ct);
        if (attempt is null || attempt.IssuanceBlocked || attempt.NextRecoveryAtUtc > UtcNow() ||
            attempt.PaymentState is not (CheckoutPaymentState.Dispatched or CheckoutPaymentState.Unknown or CheckoutPaymentState.Succeeded)) return;

        if (order.Status == OrderStatus.Paid)
        {
            attempt.Close(order);
            await context.SaveChangesAsync(ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(attempt.PaymentKey) || attempt.AmountToPay is null or < 0 ||
            string.IsNullOrWhiteSpace(attempt.ChargeCurrency))
        {
            attempt.MarkPaymentReconciliationRequired(order, "Missing payment facts.");
            await context.SaveChangesAsync(ct);
            return;
        }

        // Fence any stale worker before querying the external payment provider.
        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        var expectedCurrency = attempt.ChargeCurrency ?? ChargeCurrency;
        PaymentProviderResult status;
        if (attempt.PaymentState == CheckoutPaymentState.Succeeded && !string.IsNullOrWhiteSpace(attempt.ProviderPaymentId))
        {
            status = new PaymentProviderResult(
                PaymentProviderStatus.Succeeded,
                attempt.ProviderPaymentId,
                attempt.AmountToPay.Value,
                expectedCurrency);
        }
        else
        {
            try
            {
                status = await paymentProvider.GetPaymentStatusAsync(
                    new GetPaymentStatusRequest(
                        attempt.Id,
                        attempt.PaymentKey,
                        attempt.ProviderPaymentId,
                        attempt.AmountToPay.Value,
                        expectedCurrency),
                    ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Payment lookup unavailable for {OrderId}", orderId);
                attempt.SchedulePaymentRecovery(order, UtcNow());
                await context.SaveChangesAsync(ct);
                return;
            }
        }

        if (status.Status == PaymentProviderStatus.Conflict)
        {
            attempt.MarkPaymentReconciliationRequired(order, status.ErrorMessage ?? "Provider payment conflict.");
            await context.SaveChangesAsync(CancellationToken.None);
            return;
        }

        if (status.Status is PaymentProviderStatus.Pending or PaymentProviderStatus.RequiresAction or PaymentProviderStatus.Unknown)
        {
            attempt.SchedulePaymentRecovery(order, UtcNow());
            await context.SaveChangesAsync(ct);
            return;
        }

        if (status.Status == PaymentProviderStatus.Declined)
        {
            await RecordDeclineAsync(order, attempt, status.ErrorMessage ?? "Payment declined", ct);
            if (NeedsGoldRecovery(order.GoldCheckoutState))
                await RecoverGoldOrderAsync(orderId, ct);
            return;
        }

        if (status.Status == PaymentProviderStatus.Succeeded)
        {
            if (string.IsNullOrWhiteSpace(status.ProviderPaymentId) ||
                status.Amount != attempt.AmountToPay.Value ||
                !string.Equals(status.Currency, expectedCurrency, StringComparison.Ordinal))
            {
                attempt.MarkPaymentReconciliationRequired(order, "Provider success evidence does not match attempt amount, currency, or reference.");
                await context.SaveChangesAsync(CancellationToken.None);
                return;
            }

            attempt.ObservePaymentSucceeded(order, status.ProviderPaymentId);
            await context.SaveChangesAsync(CancellationToken.None);
            await ConfirmOrderAsync(orderId, attempt, status.ProviderPaymentId, expectedCurrency, attempt.UserId, attempt.DebitPoints ?? 0, ct);
        }
    }

    public Task RecoverTechnicalRefundsAsync(CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => RecoverTechnicalRefundsCoreAsync(ct));

    private async Task RecoverTechnicalRefundsCoreAsync(CancellationToken ct)
    {
        DateTime now = UtcNow();
        List<Guid> orderIds = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.ClosedAt == null &&
                        a.IssuanceBlocked &&
                        (a.PaymentState == CheckoutPaymentState.TechnicalRefundPending ||
                         (a.PaymentState == CheckoutPaymentState.TechnicalRefunded &&
                          context.Orders.Any(o => o.Id == a.OrderId && o.Status != OrderStatus.Failed))) &&
                        (a.NextRecoveryAtUtc == null || a.NextRecoveryAtUtc <= now))
            .OrderBy(a => a.NextRecoveryAtUtc ?? a.CreatedAt).ThenBy(a => a.Id)
            .Take(100)
            .Select(a => a.OrderId.Value)
            .ToListAsync(ct);

        foreach (Guid orderId in orderIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
                if (!checkoutLock.IsAcquired) continue;
                using CancellationTokenSource recoveryCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
                await RecoverTechnicalRefundForOrderAsync(orderId, recoveryCancellation.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "D6 technical refund recovery failed for Order {OrderId}", orderId);
            }
        }
    }

    private async Task RecoverTechnicalRefundForOrderAsync(Guid orderId, CancellationToken ct)
    {
        var orderEntityId = new EntityId<Order>(orderId);
        context.ClearChangeTracker();
        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == orderEntityId, ct);
        if (order is null) return;

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(
            a => a.OrderId == order.Id && a.ClosedAt == null && a.IssuanceBlocked && (a.PaymentState == CheckoutPaymentState.TechnicalRefundPending ||
                         (a.PaymentState == CheckoutPaymentState.TechnicalRefunded &&
                          context.Orders.Any(o => o.Id == a.OrderId && o.Status != OrderStatus.Failed))), ct);
        if (attempt is null || attempt.NextRecoveryAtUtc > UtcNow()) return;

        // D6 preconditions: order must not be finalized, no ticket issued/used, no competing refund owner.
        var tickets = await context.Tickets.IgnoreQueryFilters()
            .Where(t => t.OrderId == order.Id).ToListAsync(ct);
        if (order.Status == OrderStatus.Paid ||
            tickets.Count == 0 || tickets.Any(t => t.TicketStatus != TicketStatus.Reserved) ||
            await context.PaidCancellations.AsNoTracking().AnyAsync(p => p.OrderId == order.Id, ct) ||
            await context.RefundOperations.AsNoTracking().AnyAsync(r => r.OrderId == order.Id, ct))
        {
            attempt.MarkPaymentReconciliationRequired(order, "D6 technical refund blocked: order or ticket state conflicts with non-issuance precondition.");
            await context.SaveChangesAsync(CancellationToken.None);
            return;
        }

        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        if (attempt.AmountToPay is not decimal cashAmount || cashAmount < 0m ||
            (cashAmount > 0m && string.IsNullOrWhiteSpace(attempt.ChargeCurrency)))
        {
            attempt.MarkPaymentReconciliationRequired(order, "Missing or invalid payment facts.");
            await context.SaveChangesAsync(ct);
            return;
        }
        string currency = attempt.ChargeCurrency ?? ChargeCurrency;

        if (attempt.PaymentState == CheckoutPaymentState.TechnicalRefunded)
        {
            if (cashAmount > 0 && string.IsNullOrWhiteSpace(attempt.ProviderRefundId))
            {
                attempt.MarkPaymentReconciliationRequired(order, "Missing confirmed refund reference.");
                await context.SaveChangesAsync(ct);
                return;
            }
        }
        else if (cashAmount == 0m)
        {
            // D6: Zero monetary part skips provider call cleanly.
            attempt.ConfirmTechnicalRefunded(order, null);
            await context.SaveChangesAsync(CancellationToken.None);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(attempt.ProviderPaymentId) || string.IsNullOrWhiteSpace(attempt.TechnicalRefundKey))
            {
                attempt.MarkPaymentReconciliationRequired(order, "D6 technical refund missing provider adapter or confirmed payment evidence.");
                await context.SaveChangesAsync(CancellationToken.None);
                return;
            }

            // First check lookup in case a previous refund ACK was lost (D6/T028).
            RefundProviderResult refundStatus;
            try
            {
                var lookup = await paymentProvider.GetRefundStatusAsync(
                    new GetRefundStatusRequest(attempt.Id, attempt.TechnicalRefundKey, attempt.ProviderRefundId, attempt.ProviderPaymentId, cashAmount, currency), ct);
                if (lookup.Status != PaymentProviderStatus.Unknown || lookup.ErrorCode != "not_found" ||
                    !string.IsNullOrWhiteSpace(attempt.ProviderRefundId) || !string.IsNullOrWhiteSpace(lookup.ProviderRefundId))
                {
                    refundStatus = lookup;
                }
                else
                {
                    refundStatus = await paymentProvider.CreateRefundAsync(
                        new CreateRefundProviderRequest(attempt.Id, attempt.TechnicalRefundKey, attempt.ProviderPaymentId, cashAmount, currency, "D6 late payment outside grace window"), ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "D6 technical refund outcome unknown for Order {OrderId}; retaining GOLD and points reserves", orderId);
                attempt.SchedulePaymentRecovery(order, UtcNow());
                await context.SaveChangesAsync(ct);
                return;
            }

            if (refundStatus.Status is PaymentProviderStatus.Conflict or PaymentProviderStatus.Declined ||
                (refundStatus.Amount.HasValue && refundStatus.Amount != cashAmount) ||
                (refundStatus.Currency != null && refundStatus.Currency != currency) ||
                (attempt.ProviderRefundId != null && refundStatus.ProviderRefundId != null && attempt.ProviderRefundId != refundStatus.ProviderRefundId) ||
                (refundStatus.Status == PaymentProviderStatus.Succeeded &&
                 (string.IsNullOrWhiteSpace(refundStatus.ProviderRefundId) || refundStatus.Amount != cashAmount || refundStatus.Currency != currency)))
            {
                attempt.MarkPaymentReconciliationRequired(order, refundStatus.ErrorMessage ?? "D6 technical refund provider conflict.");
                await context.SaveChangesAsync(CancellationToken.None);
                return;
            }

            if (refundStatus.Status != PaymentProviderStatus.Succeeded)
            {
                attempt.SchedulePaymentRecovery(order, UtcNow(), refundStatus.ProviderRefundId);
                await context.SaveChangesAsync(ct);
                return;
            }

            attempt.ConfirmTechnicalRefunded(order, refundStatus.ProviderRefundId);
            await context.SaveChangesAsync(CancellationToken.None);
        }

        // Only AFTER confirmed monetary refund (or proven 0 cash): restore spent points and GOLD!
        if (attempt.DebitPoints is > 0 && attempt.DebitState == CheckoutDebitState.Applied)
        {
            await CompensateLoyaltyPointsAsync(order, attempt, attempt.UserId, orderId, attempt.DebitPoints.Value, ct);
        }

        if (order.GoldPaymentOutcomeUnknown)
        {
            order.ResolveGoldPayment();
            await context.SaveChangesAsync(CancellationToken.None);
        }

        await FailOrderAsync(orderId, attempt, "Order.LatePaymentOutsideGrace", ct);
        if (NeedsGoldRecovery(order.GoldCheckoutState))
            await RecoverGoldOrderAsync(orderId, ct);
    }

    public Task RecoverPendingCompensationsAsync(CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => RecoverPendingCompensationsCoreAsync(ct));

    private async Task ReleaseFailedRewardsAsync(CancellationToken ct)
    {
        var cutoff = UtcNow().AddMinutes(-15);
        var pending = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.RewardSnapshotId != null && !a.RewardReleased &&
                (a.PaymentState == CheckoutPaymentState.Declined ||
                 a.PaymentState == CheckoutPaymentState.TechnicalRefunded ||
                 (a.PaymentState == CheckoutPaymentState.None && a.CreatedAt <= cutoff && a.ClosedAt == null)))
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Take(100)
            .Select(a => new { a.Id, a.OrderId }).ToListAsync(ct);

        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var checkoutLock = await CheckoutOrderLock.AcquireAsync(context, item.OrderId.Value, ct);
                if (!checkoutLock.IsAcquired) continue;
                context.ClearChangeTracker();
                var attempt = await context.CheckoutAttempts.SingleAsync(a => a.Id == item.Id, ct);
                if (attempt.RewardReleased || attempt.RewardSnapshotId is not Guid id) continue;
                if (attempt.PaymentState == CheckoutPaymentState.None && attempt.ClosedAt == null)
                {
                    // Authorization may have committed remotely. No provider dispatch was ever recorded.
                    var order = await context.Orders.SingleAsync(o => o.Id == item.OrderId, ct);
                    attempt.TakeOver(order);
                    await RecordDeclineAsync(order, attempt, "Interrupted before dispatch.", ct, rewardUnavailable: true);
                }
                if (attempt.PaymentState is not (CheckoutPaymentState.Declined or CheckoutPaymentState.TechnicalRefunded))
                    continue;
                string action = attempt.PaymentState == CheckoutPaymentState.Declined ? "DECLINED" : "REFUNDED";
                var result = await loyaltyService.TransitionRewardAsync(
                    new RewardTransition(attempt.UserId, item.OrderId.Value, item.Id, id, action), ct);
                if (result.State != "RELEASED" || result.SnapshotId != id) continue;
                await checkoutLock.EnsureHeldAsync(ct);
                attempt.ConfirmRewardRelease(id);
                await context.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Reward release pending for attempt {AttemptId}", item.Id);
            }
        }
    }

    private async Task RecoverPendingCompensationsCoreAsync(CancellationToken ct)
    {
        await ReleaseFailedRewardsAsync(ct);
        DateTime now = DateTime.UtcNow;
        List<Guid> orderIds = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.ClosedAt == null &&
                        a.DebitState == CheckoutDebitState.RefundPending &&
                        (a.NextRecoveryAtUtc == null || a.NextRecoveryAtUtc <= now))
            .OrderBy(a => a.NextRecoveryAtUtc ?? a.CreatedAt).ThenBy(a => a.Id)
            .Take(100)
            .Select(a => a.OrderId.Value)
            .ToListAsync(ct);

        foreach (Guid orderId in orderIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using CheckoutOrderLock checkoutLock = await CheckoutOrderLock.AcquireAsync(context, orderId, ct);
                if (!checkoutLock.IsAcquired) continue;
                using CancellationTokenSource recoveryCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(ct, checkoutLock.ConnectionLost);
                await RecoverPendingCompensationForOrderAsync(orderId, recoveryCancellation.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Pending debit compensation recovery failed for Order {OrderId}", orderId);
            }
        }
    }

    private async Task RecoverPendingCompensationForOrderAsync(Guid orderId, CancellationToken ct)
    {
        var orderEntityId = new EntityId<Order>(orderId);
        // PaidOrderCancellation exclusively owns Paid cancellations; never duplicate its compensation.
        if (await context.PaidCancellations.AsNoTracking().AnyAsync(p => p.OrderId == orderEntityId, ct))
            return;

        context.ClearChangeTracker();
        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == orderEntityId, ct);
        if (order is null || order.Status == OrderStatus.Paid)
            return;

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(
            a => a.OrderId == order.Id && a.ClosedAt == null && a.DebitState == CheckoutDebitState.RefundPending, ct);
        if (attempt is null || attempt.DebitPoints is not > 0 || string.IsNullOrWhiteSpace(attempt.RefundKey))
            return;

        // Fence any prior owner before performing the external network call.
        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        var (success, error) = await InvokeBoundedRefundAsync(
            attempt.UserId, attempt.DebitPoints.Value, orderId, attempt.RefundKey);

        if (success)
        {
            attempt.ConfirmDebitRefunded(order);
            order.ResolveGoldPayment();
            await FailOrderAsync(orderId, attempt, "Recovered loyalty refund.", CancellationToken.None);
            logger.LogInformation("Recovered pending debit refund for Order {OrderId}", orderId);
            return;
        }

        var permanent = IsPermanentRefundConflict(error);
        attempt.RecordRefundFailure(order, error, permanent, DateTime.UtcNow);
        await context.SaveChangesAsync(CancellationToken.None);
        logger.LogWarning(
            "Debit refund retry {Attempt} failed for Order {OrderId} (permanent={Permanent}): {Error}",
            attempt.CompensationAttempts, orderId, permanent, error);
    }

    private static bool IsPermanentRefundConflict(string error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        return error.Contains("Idempotency", StringComparison.OrdinalIgnoreCase)
            || error.Contains("reconciliation", StringComparison.OrdinalIgnoreCase)
            || error.Contains("mismatch", StringComparison.OrdinalIgnoreCase)
            || error.Contains("No successful checkout debit", StringComparison.OrdinalIgnoreCase)
            || error.Contains("already been compensated", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(bool Success, string Error)> InvokeBoundedRefundAsync(
        Guid userId, int pointsToDeduct, Guid orderId, string refundKey)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var result = await loyaltyService.RefundPointsAsync(userId, pointsToDeduct, orderId, refundKey, timeout.Token);
            return (result.Success, result.Error ?? string.Empty);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task RecordDeclineAsync(Order order, CheckoutAttempt attempt, string reason, CancellationToken ct, bool rewardUnavailable = false)
    {
        attempt.ObservePaymentDeclined(order, rewardUnavailable);
        if (order.GoldPaymentOutcomeUnknown) order.ResolveGoldPayment();
        if (attempt.DebitState == CheckoutDebitState.Applied && attempt.DebitPoints is > 0)
            attempt.BeginDebitRefund(order, DeterministicGuid.Create($"refund-{order.Id.Value}").ToString());

        // Commit the decline, ticket release and refund obligation before contacting Loyalty.
        await FailOrderAsync(order.Id.Value, attempt, reason, CancellationToken.None);
        if (attempt.DebitState == CheckoutDebitState.RefundPending && attempt.DebitPoints is int points)
            await CompensateLoyaltyPointsAsync(order, attempt, order.UserId, order.Id.Value, points, ct);
    }

    private async Task<bool> CompensateLoyaltyPointsAsync(
        Order order, CheckoutAttempt attempt, Guid userId, Guid orderId, int pointsToDeduct, CancellationToken ct)
    {
        string refundKey = attempt.RefundKey ?? DeterministicGuid.Create($"refund-{orderId}").ToString();
        if (attempt.DebitState != CheckoutDebitState.RefundPending)
        {
            attempt.BeginDebitRefund(order, refundKey);
            await context.SaveChangesAsync(CancellationToken.None);
        }

        var (success, error) = await InvokeBoundedRefundAsync(userId, pointsToDeduct, orderId, refundKey);

        if (!success)
        {
            var permanent = IsPermanentRefundConflict(error);
            attempt.RecordRefundFailure(order, error, permanent, DateTime.UtcNow);
            await context.SaveChangesAsync(CancellationToken.None);
            logger.LogCritical(
                "SAGA COMPENSATION FAILED: Could not refund {Points} points for user {UserId}, Order {OrderId} (permanent={Permanent}). " +
                "Durable recovery scheduled. Refund error: {Error}",
                pointsToDeduct, userId, orderId, permanent, error);
            return false;
        }

        attempt.ConfirmDebitRefunded(order);
        if (attempt.PaymentState == CheckoutPaymentState.None)
        {
            // Cancellation of an uncertain debit has no monetary dispatch to recover.
            order.ResolveGoldPayment();
            await FailOrderAsync(orderId, attempt, "Order cancelled after refunding applied debit.", CancellationToken.None);
            return true;
        }
        if (order.Status == OrderStatus.Failed && !NeedsGoldRecovery(order.GoldCheckoutState))
            attempt.Close(order, "Payment.Failed");
        await context.SaveChangesAsync(CancellationToken.None);
        logger.LogWarning(
            "Payment failed for Order {OrderId}. Successfully refunded {Points} points to user {UserId}.",
            orderId, pointsToDeduct, userId);
        return true;
    }

    private async Task<Result<Guid>> ConfirmOrderAsync(
        Guid orderId, CheckoutAttempt attempt, string transactionId, string currency, Guid userId, int pointsUsed, CancellationToken ct)
    {
        var order = await context.Orders
            .FirstOrDefaultAsync(o => o.Id == new EntityId<Order>(orderId), ct);

        if (order == null)
            return Result.Failure<Guid>(new Error("Order.NotFound", "Order not found"));

        // Replay of an already finalized Paid order returns original result without re-checking D6 window.
        if (order.Status == OrderStatus.Paid)
        {
            order.MarkAsPaid(transactionId, currency);
            return Result.Success(order.Id.Value);
        }

        await using var transaction = context.Database.IsRelational() && context.Database.CurrentTransaction is null
            ? await context.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : null;
        if (transaction is not null)
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM sessions WHERE id = {order.SessionId.Value} FOR SHARE", ct);
        }

        var session = await context.Sessions.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == order.SessionId, ct);
        var issuanceTimeUtc = UtcNow();
        if (session is null || attempt.PaymentStartedAtUtc is null ||
            !CheckoutGracePolicy.CanIssueTickets(session, attempt.GraceMinutes, attempt.PaymentStartedAtUtc.Value, issuanceTimeUtc))
        {
            const string latePayment = "Confirmed payment arrived outside the D6 ticket issuance window; technical refund required.";
            attempt.MarkIssuanceBlocked(order, "Order.LatePaymentOutsideGrace", latePayment);
            attempt.ObservePaymentSucceeded(order, transactionId);
            attempt.BeginTechnicalRefund(order, DeterministicGuid.Create($"tech-refund-{orderId}").ToString());
            if (order.GoldCheckoutState == GoldCheckoutState.Consumed)
                order.BeginGoldPayment();
            if (order.Status == OrderStatus.PaymentProcessing)
                order.MarkPaymentOutcomeUnknown();
            await context.SaveChangesAsync(CancellationToken.None);
            if (transaction is not null) await transaction.CommitAsync(CancellationToken.None);
            return Result.Failure<Guid>(new Error(
                "Order.LatePaymentOutsideGrace",
                latePayment));
        }

        if (pointsUsed > 0)
            order.ApplyLoyaltyDiscount(pointsUsed);

        order.MarkAsPaid(transactionId, currency);
        order.CompleteGoldCheckout();
        attempt.Close(order);

        List<Ticket> tickets = await context.Tickets.IgnoreQueryFilters()
            .Where(ticket => ticket.OrderId == order.Id).ToListAsync(ct);
        foreach (Ticket ticket in tickets)
            ticket.ConfirmPurchase(order);

        int ticketCount = tickets.Count;

        await publishEndpoint.Publish(new TicketPurchasedEvent(
            order.UserId,
            order.Id.Value,
            order.TotalAmount,
            ticketCount,
            order.PaidAt ?? throw new InvalidOperationException("Confirmed order is missing its persisted payment time.")
        ), ct);
        await context.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);

        return Result.Success(order.Id.Value);
    }

    private async Task<Result<Guid>> FailOrderAsync(Guid orderId, CheckoutAttempt attempt, string reason, CancellationToken ct)
    {
        var order = await context.Orders.FindAsync([new EntityId<Order>(orderId)], ct);
        if (order != null)
        {
            List<Ticket> tickets = await context.Tickets.IgnoreQueryFilters()
                .Where(ticket => ticket.OrderId == order.Id && ticket.TicketStatus == TicketStatus.Reserved)
                .ToListAsync(ct);
            order.MarkAsFailed();
            if (attempt.DebitState is not (CheckoutDebitState.RefundPending or CheckoutDebitState.ReconciliationRequired)
                && !NeedsGoldRecovery(order.GoldCheckoutState))
            {
                attempt.Close(order, "Payment.Failed");
            }
            foreach (Ticket ticket in tickets)
                ticket.ReleaseReservation(order);
            await context.SaveChangesAsync(ct);
        }

        return Result.Failure<Guid>(new Error("Payment.Failed", reason));
    }
}
