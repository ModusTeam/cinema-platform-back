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
    IPaymentService paymentService,
    ISeatLockingService seatLockingService,
    IGoldUpgradePricingService goldUpgradePricingService,
    IPublishEndpoint publishEndpoint,
    ILogger<OrderCheckoutOrchestrator> logger,
    TimeProvider? timeProvider = null,
    CheckoutPolicyOptions? policyOptions = null,
    IPaymentProviderAdapter? paymentProvider = null) : IOrderCheckoutOrchestrator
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

                if (existing.Status == OrderStatus.Paid)
                    return Result.Success(orderId);

                if (priorAttempt.ClosedAt is null)
                {
                    if (priorAttempt.DebitState is CheckoutDebitState.Pending or CheckoutDebitState.Unknown)
                        return await ResumeUnknownDebitAsync(userId, orderId, paymentToken, checkoutLock, ct);
                    return Result.Failure<Guid>(new Error("Order.CheckoutInProgress", "Checkout or recovery is already in progress."));
                }

                if (priorAttempt.DebitState is CheckoutDebitState.Refunded or CheckoutDebitState.ClosedWithoutDebit)
                {
                    return Result.Failure<Guid>(new Error(
                        "Order.InvalidState",
                        "Cannot charge an order whose loyalty debit was refunded or closed."));
                }

                if (priorAttempt.FailureCode == "Order.QuoteChanged")
                {
                    var replayQuote = await TryBuildFreshQuoteForOrderAsync(existing, applyGoldUpgrade, useLoyaltyPoints, ct);
                    return Result.Failure<Guid>(new Error(
                        "Order.QuoteChanged",
                        "Checkout quote has changed. Please review and confirm the updated price.",
                        replayQuote));
                }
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
                await ResetUnchargedClaimAsync(order, attempt, ct, verification.Error.Code);
                return Result.Failure<Guid>(verification.Error);
            }
            verifiedQuote = verification.Value;
        }

        if (applyGoldUpgrade && tickets.All(ticket => !ticket.IsGoldUpgraded))
        {
            var sessionWithPricing = await context.Sessions
                .Include(s => s.Pricing)
                .ThenInclude(p => p!.PricingItems)
                .FirstOrDefaultAsync(s => s.Id == new EntityId<Session>(trustedSessionId), ct);

            if (sessionWithPricing is null)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                await ResetUnchargedClaimAsync(order, attempt, ct);
                return Result.Failure<Guid>(new Error("Session.NotFound", "Session not found."));
            }

            var goldUpgradeQuoteResult = verifiedQuote?.GoldQuote is not null
                ? Result.Success(verifiedQuote.GoldQuote)
                : await goldUpgradePricingService.CalculateAsync(
                    sessionWithPricing,
                    tickets
                        .Where(t => !t.IsGoldUpgraded)
                        .Select(t => new GoldUpgradeTicketPrice(t.SeatId.Value, t.PriceSnapshot))
                        .ToList(),
                    ct);

            if (goldUpgradeQuoteResult.IsFailure)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                await ResetUnchargedClaimAsync(order, attempt, ct);
                return Result.Failure<Guid>(goldUpgradeQuoteResult.Error);
            }

            var goldUpgradeQuote = goldUpgradeQuoteResult.Value;
            if (!goldUpgradeQuote.IsApplied)
            {
                await seatLockingService.UnlockSeatsAsync(trustedSessionId, trustedSeatIds, userId, ct);
                await ResetUnchargedClaimAsync(order, attempt, ct);
                return Result.Failure<Guid>(new Error(
                    "Order.NoEligibleTickets",
                    goldUpgradeQuote.Reason ?? "Select at least one premium or VIP seat to apply GOLD upgrade."));
            }


            Ticket? ticketToUpgrade = tickets
                .Where(t => !t.IsGoldUpgraded)
                .OrderByDescending(t => t.PriceSnapshot)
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
                await ResetUnchargedClaimAsync(order, attempt, ct, "Order.GoldUpgradeFailed");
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
                return Result.Failure<Guid>(new Error(
                    "Order.GoldUpgradeFailed",
                    $"Gold upgrade failed: {goldUpgradeResult.Error}",
                    updatedNoGoldQuote));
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
                await ResetUnchargedClaimAsync(order, attempt, ct, loyaltyDiscountResult.Error.Code);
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
        if (session is not null && !CheckoutGracePolicy.CanStartPayment(session, nowUtc))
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

    private async Task ResetUnchargedClaimAsync(Order order, CheckoutAttempt attempt, CancellationToken ct, string? failureCode = null)
    {
        order.ResetPaymentBeforeCharge();
        attempt.Close(order, failureCode);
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
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == order.SessionId, ct);
        if (session is null)
            return Result.Failure<VerifiedQuotePricing>(new Error("Session.NotFound", "Session not found."));

        var evaluated = await EvaluateFreshQuoteAsync(userId, order, tickets, session, applyGoldUpgrade, useLoyaltyPoints, ct);
        if (evaluated.IsFailure)
            return Result.Failure<VerifiedQuotePricing>(evaluated.Error);

        var (freshQuote, freshPreview, goldQuote) = evaluated.Value;
        var quote = await context.CheckoutQuotes.AsNoTracking()
            .SingleOrDefaultAsync(q => q.Id == quoteId && q.UserId == userId, ct);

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
            await context.SaveChangesAsync(ct);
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
        await context.SaveChangesAsync(ct);
        return evaluated.Value.Preview;
    }

    private async Task<Result<(CheckoutQuote Quote, CheckoutPreviewDto Preview, GoldUpgradePricingQuote? GoldQuote)>> EvaluateFreshQuoteAsync(
        Guid userId,
        Order order,
        List<Ticket> tickets,
        Session session,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        CancellationToken ct)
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
                    tickets.Select(t => new GoldUpgradeTicketPrice(t.SeatId.Value, t.PriceSnapshot)).ToList(),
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
                var (isAllowed, points, amountToPay) = await loyaltyService.CalculateDiscountAsync(userId, amountAfterGold, ct);
                if (!isAllowed || points <= 0)
                {
                    const string reason = "Not enough loyalty points to apply a discount.";
                    warnings.Add(reason);
                    pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                        true, false, false, 0, 0m, amountAfterGold,
                        CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance, reason);
                }
                else
                {
                    pointsPreview = new CheckoutLoyaltyPointsPreviewDto(
                        true, true, true, points, points, amountToPay, null, null);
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

    private async Task<PaymentResult> ProcessPaymentAfterDebitAsync(
        Order order, CheckoutAttempt attempt, decimal amountToPay, string currency, string paymentToken, int pointsToDeduct, CheckoutOrderLock checkoutLock, CancellationToken ct)
    {
        Guid userId = order.UserId;
        Guid orderId = order.Id.Value;
        if (attempt.DebitState is CheckoutDebitState.Refunded or CheckoutDebitState.ClosedWithoutDebit)
        {
            return PaymentResult.Failure("Cannot charge an order whose loyalty debit was refunded or closed.");
        }

        if (order.GoldCheckoutState == GoldCheckoutState.Consumed)
        {
            // A crash during charge must not free potentially paid seats.
            order.BeginGoldPayment();
        }
        attempt.BeginPaymentDispatch(order, $"payment-{attempt.Id:N}", amountToPay, currency, UtcNow());
        await context.SaveChangesAsync(ct);
        await checkoutLock.EnsureHeldAsync(ct);
        PaymentResult paymentResult;
        try
        {
            paymentResult = await paymentService.ProcessPaymentAsync(amountToPay, currency, paymentToken, ct);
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
            attempt.ObservePaymentDeclined(order);
            if (order.GoldPaymentOutcomeUnknown)
            {
                order.ResolveGoldPayment();
            }
            await context.SaveChangesAsync(CancellationToken.None);
            if (pointsToDeduct > 0)
            {
                await CompensateLoyaltyPointsAsync(order, attempt, userId, orderId, pointsToDeduct, ct);
            }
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

                return await FailOrderAsync(orderId, attempt, paymentResult.ErrorMessage!, ct);
            }

            return await ConfirmOrderAsync(orderId, attempt, paymentResult.TransactionId!, currency, userId, attempt.DebitPoints.Value, ct);
        }

        if (resolution.Status == CheckoutDebitResolutionStatus.ClosedWithoutDebit)
        {
            attempt.MarkDebitClosedWithoutDebit(order);
            await context.SaveChangesAsync(ct);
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
        if (attempt is null || attempt.DebitPoints is not > 0 || string.IsNullOrEmpty(attempt.DebitKey))
            return Result.Failure<Guid>(new Error("Order.InvalidState", "No uncertain loyalty debit to cancel."));

        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        var resolution = await loyaltyService.ResolveCheckoutDebitAsync(
            userId, orderId, attempt.DebitPoints.Value, attempt.DebitKey, closeIfAbsent: true, ct);

        if (resolution.Status == CheckoutDebitResolutionStatus.ClosedWithoutDebit)
        {
            attempt.MarkDebitClosedWithoutDebit(order);
            await context.SaveChangesAsync(ct);
            await FailOrderAsync(orderId, attempt, "Order cancelled after closing absent debit.", ct);
            return Result.Success(orderId);
        }

        if (resolution.Status == CheckoutDebitResolutionStatus.Applied)
        {
            attempt.ConfirmDebitApplied(order);
            await context.SaveChangesAsync(ct);
            var refunded = await CompensateLoyaltyPointsAsync(order, attempt, userId, orderId, attempt.DebitPoints.Value, ct);
            if (!refunded)
                return Result.Failure<Guid>(new Error("Loyalty.RefundPending", "Loyalty debit refund is pending recovery."));

            await FailOrderAsync(orderId, attempt, "Order cancelled after refunding applied debit.", ct);
            return Result.Success(orderId);
        }

        attempt.MarkDebitReconciliationRequired(order);
        await context.SaveChangesAsync(CancellationToken.None);
        return Result.Failure<Guid>(new Error("Loyalty.DebitOutcomeUnknown", "Loyalty points deduction outcome requires manual reconciliation."));
    }

    public Task RecoverPendingPaymentsAsync(CancellationToken ct)
        => new CheckoutExecutionStrategy(context).ExecuteAsync(() => RecoverPendingPaymentsCoreAsync(ct));

    private async Task RecoverPendingPaymentsCoreAsync(CancellationToken ct)
    {
        if (paymentProvider is null) return;
        List<Guid> orderIds = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.ClosedAt == null &&
                        !a.IssuanceBlocked &&
                        (a.PaymentState == CheckoutPaymentState.Dispatched ||
                         a.PaymentState == CheckoutPaymentState.Unknown ||
                         a.PaymentState == CheckoutPaymentState.Succeeded))
            .OrderBy(a => a.CreatedAt)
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
        if (paymentProvider is null) return;
        var orderEntityId = new EntityId<Order>(orderId);
        context.ClearChangeTracker();
        var order = await context.Orders.SingleOrDefaultAsync(o => o.Id == orderEntityId, ct);
        if (order is null) return;

        var attempt = await context.CheckoutAttempts.SingleOrDefaultAsync(
            a => a.OrderId == order.Id && a.ClosedAt == null, ct);
        if (attempt is null || attempt.IssuanceBlocked) return;

        if (order.Status == OrderStatus.Paid)
        {
            attempt.Close(order);
            await context.SaveChangesAsync(ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(attempt.PaymentKey) || attempt.AmountToPay is null)
            return;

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
            status = await paymentProvider.GetPaymentStatusAsync(
                new GetPaymentStatusRequest(
                    attempt.Id,
                    attempt.PaymentKey,
                    attempt.ProviderPaymentId,
                    attempt.AmountToPay.Value,
                    expectedCurrency),
                ct);
        }

        if (status.Status == PaymentProviderStatus.Conflict)
        {
            attempt.MarkPaymentReconciliationRequired(order, status.ErrorMessage ?? "Provider payment conflict.");
            await context.SaveChangesAsync(CancellationToken.None);
            return;
        }

        if (status.Status is PaymentProviderStatus.Pending or PaymentProviderStatus.RequiresAction or PaymentProviderStatus.Unknown)
        {
            // Retain seats, GOLD quota, and points until authoritative final outcome.
            return;
        }

        if (status.Status == PaymentProviderStatus.Declined)
        {
            attempt.ObservePaymentDeclined(order);
            if (order.GoldPaymentOutcomeUnknown) order.ResolveGoldPayment();
            await context.SaveChangesAsync(CancellationToken.None);

            if (attempt.DebitPoints is > 0 && attempt.DebitState == CheckoutDebitState.Applied)
                await CompensateLoyaltyPointsAsync(order, attempt, attempt.UserId, orderId, attempt.DebitPoints.Value, ct);

            await FailOrderAsync(orderId, attempt, status.ErrorMessage ?? "Payment declined", ct);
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
                        a.PaymentState == CheckoutPaymentState.TechnicalRefundPending &&
                        (a.NextRecoveryAtUtc == null || a.NextRecoveryAtUtc <= now))
            .OrderBy(a => a.NextRecoveryAtUtc)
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
            a => a.OrderId == order.Id && a.ClosedAt == null && a.IssuanceBlocked && a.PaymentState == CheckoutPaymentState.TechnicalRefundPending, ct);
        if (attempt is null) return;

        // D6 preconditions: order must not be finalized, no ticket issued/used, no competing refund owner.
        var tickets = await context.Tickets.IgnoreQueryFilters()
            .Where(t => t.OrderId == order.Id).ToListAsync(ct);
        if (order.Status == OrderStatus.Paid ||
            tickets.Any(t => t.TicketStatus is TicketStatus.Valid or TicketStatus.Used) ||
            await context.PaidCancellations.AsNoTracking().AnyAsync(p => p.OrderId == order.Id, ct) ||
            await context.RefundOperations.AsNoTracking().AnyAsync(r => r.OrderId == order.Id, ct))
        {
            attempt.MarkPaymentReconciliationRequired(order, "D6 technical refund blocked: order or ticket state conflicts with non-issuance precondition.");
            await context.SaveChangesAsync(CancellationToken.None);
            return;
        }

        attempt.TakeOver(order);
        await context.SaveChangesAsync(ct);

        decimal cashAmount = attempt.AmountToPay ?? 0m;
        string currency = attempt.ChargeCurrency ?? ChargeCurrency;

        if (cashAmount == 0m)
        {
            // D6: Zero monetary part skips provider call cleanly.
            attempt.ConfirmTechnicalRefunded(order, null);
            await context.SaveChangesAsync(CancellationToken.None);
        }
        else
        {
            if (paymentProvider is null || string.IsNullOrWhiteSpace(attempt.ProviderPaymentId) || string.IsNullOrWhiteSpace(attempt.TechnicalRefundKey))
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
                if (lookup.Status is PaymentProviderStatus.Succeeded or PaymentProviderStatus.Pending or PaymentProviderStatus.Conflict)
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
                return;
            }

            if (refundStatus.Status == PaymentProviderStatus.Conflict)
            {
                attempt.MarkPaymentReconciliationRequired(order, refundStatus.ErrorMessage ?? "D6 technical refund provider conflict.");
                await context.SaveChangesAsync(CancellationToken.None);
                return;
            }

            if (refundStatus.Status != PaymentProviderStatus.Succeeded)
            {
                // Pending/Unknown/Declined: keep GOLD & points reserves intact until money refund is proven.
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

    private async Task RecoverPendingCompensationsCoreAsync(CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        List<Guid> orderIds = await context.CheckoutAttempts.AsNoTracking()
            .Where(a => a.ClosedAt == null &&
                        a.DebitState == CheckoutDebitState.RefundPending &&
                        (a.NextRecoveryAtUtc == null || a.NextRecoveryAtUtc <= now))
            .OrderBy(a => a.NextRecoveryAtUtc)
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
            if (!NeedsGoldRecovery(order.GoldCheckoutState))
                attempt.Close(order, "Payment.Failed");
            await context.SaveChangesAsync(CancellationToken.None);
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

    private async Task<bool> CompensateLoyaltyPointsAsync(
        Order order, CheckoutAttempt attempt, Guid userId, Guid orderId, int pointsToDeduct, CancellationToken ct)
    {
        string refundKey = DeterministicGuid.Create($"refund-{orderId}").ToString();
        attempt.BeginDebitRefund(order, refundKey);
        await context.SaveChangesAsync(CancellationToken.None);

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
        if (session is not null &&
            !CheckoutGracePolicy.CanIssueTickets(session, attempt.GraceMinutes, attempt.PaymentStartedAtUtc ?? attempt.CreatedAt, issuanceTimeUtc))
        {
            attempt.MarkIssuanceBlocked(order, "Order.LatePaymentOutsideGrace");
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
                "Confirmed payment arrived outside the D6 ticket issuance window; technical refund required."));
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
