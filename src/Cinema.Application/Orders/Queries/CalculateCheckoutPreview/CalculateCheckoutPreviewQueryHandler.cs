using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Settings;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Application.Orders.Queries.CalculateCheckoutPreview;

public class CalculateCheckoutPreviewQueryHandler(
    IApplicationDbContext context,
    ICurrentUserService currentUser,
    ILoyaltyService loyaltyService,
    IPriceCalculator priceCalculator,
    IGoldUpgradePricingService goldUpgradePricingService,
    ISeatTypeProvider seatTypeProvider,
    ILogger<CalculateCheckoutPreviewQueryHandler> logger,
    CheckoutPolicyOptions? policyOptions = null)
    : IRequestHandler<CalculateCheckoutPreviewQuery, Result<CheckoutPreviewDto>>
{
    private const string Currency = "UAH";
    private readonly CheckoutPolicyOptions _policy = policyOptions ?? new CheckoutPolicyOptions();

    public async Task<Result<CheckoutPreviewDto>> Handle(
        CalculateCheckoutPreviewQuery request,
        CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId is null)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Auth.Required", "User not authenticated"));
        }

        var seatIds = request.SeatIds.Distinct().ToList();
        var sessionId = new EntityId<Session>(request.SessionId);

        var session = await context.Sessions
            .Include(s => s.Pricing)
            .ThenInclude(p => p!.PricingItems)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall)
            .ThenInclude(h => h!.Cinema)
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);

        if (session is null)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Session.NotFound", "Session not found"));
        }

        if (session.StartTime <= DateTime.UtcNow)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Session.Started", "Cannot calculate checkout preview for a started session."));
        }

        if (session.Pricing is null)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Pricing.NotFound", "Pricing not found"));
        }

        var targetSeatIds = seatIds.Select(id => new EntityId<Seat>(id)).ToList();
        var seats = await context.Seats
            .AsNoTracking()
            .Where(s => targetSeatIds.Contains(s.Id))
            .ToListAsync(ct);

        if (seats.Count != seatIds.Count)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Order.SeatsNotFound", "Mismatch in seat availability."));
        }

        if (seats.Any(s => s.HallId != session.HallId))
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Order.SeatsWrongHall", "Selected seats belong to a different hall."));
        }

        if (seats.Any(s => s.Status != SeatStatus.Active))
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Order.SeatsNotActive", "Seats not active."));
        }

        Order? existingOrder = null;
        Dictionary<Guid, decimal>? reservedTicketPrices = null;
        Dictionary<Guid, decimal?>? reservedStandardPrices = null;
        if (request.OrderId.HasValue)
        {
            var orderId = new EntityId<Order>(request.OrderId.Value);
            existingOrder = await context.Orders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == userId.Value, ct);
            if (existingOrder is null)
            {
                return Result.Failure<CheckoutPreviewDto>(
                    new Error("Order.NotFound", "Order not found or unauthorized."));
            }

            if (existingOrder.Status != OrderStatus.Pending)
            {
                return Result.Failure<CheckoutPreviewDto>(
                    new Error("Order.InvalidState", "Only pending orders can be previewed for checkout."));
            }

            if (existingOrder.SessionId != sessionId)
            {
                return Result.Failure<CheckoutPreviewDto>(
                    new Error("Order.InvalidState", "Order does not match the requested session."));
            }

            var orderTickets = await context.Tickets
                .AsNoTracking()
                .Where(t => t.OrderId == existingOrder.Id && t.TicketStatus == TicketStatus.Reserved)
                .ToListAsync(ct);

            if (orderTickets.Count == 0)
            {
                return Result.Failure<CheckoutPreviewDto>(
                    new Error("Order.InvalidState", "Order has no reserved tickets."));
            }

            var orderSeatIds = orderTickets.Select(t => t.SeatId.Value).Order().ToList();
            if (seatIds.Count == 0)
            {
                seatIds = orderSeatIds;
                targetSeatIds = seatIds.Select(id => new EntityId<Seat>(id)).ToList();
                seats = await context.Seats
                    .AsNoTracking()
                    .Where(s => targetSeatIds.Contains(s.Id))
                    .ToListAsync(ct);
            }
            else if (!seatIds.Order().SequenceEqual(orderSeatIds))
            {
                return Result.Failure<CheckoutPreviewDto>(
                    new Error("Order.InvalidState", "Requested seats do not match the reserved order."));
            }

            reservedTicketPrices = orderTickets.ToDictionary(t => t.SeatId.Value, t => t.PriceSnapshot);
            reservedStandardPrices = orderTickets.ToDictionary(t => t.SeatId.Value, t => t.StandardPriceSnapshot);
        }

        var areSeatsSold = await context.Tickets
            .AsNoTracking()
            .AnyAsync(t => targetSeatIds.Contains(t.SeatId)
                           && t.SessionId == sessionId
                           && (existingOrder == null || t.OrderId != existingOrder.Id)
                           && (t.TicketStatus == TicketStatus.Reserved || t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Used), ct);

        if (areSeatsSold)
        {
            return Result.Failure<CheckoutPreviewDto>(
                new Error("Order.SeatsSold", "Seats already sold."));
        }

        List<SelectedTicketPreview> selectedTickets;
        try
        {
            selectedTickets = BuildSelectedTickets(seatIds, seats, session, reservedTicketPrices, reservedStandardPrices);
        }
        catch (PricingConflictException ex)
        {
            return Result.Failure<CheckoutPreviewDto>(new Error("Pricing.Conflict", ex.Message));
        }
        catch (PriceNotConfiguredException ex)
        {
            return Result.Failure<CheckoutPreviewDto>(new Error("Pricing.NotConfigured", ex.Message));
        }

        var originalAmount = selectedTickets.Sum(t => t.OriginalPrice);
        var ticketFinalPrices = selectedTickets.ToDictionary(t => t.SeatId, t => t.OriginalPrice);
        var warnings = new List<string>();

        var goldUpgrade = await BuildGoldUpgradePreviewAsync(
            request.ApplyGoldUpgrade,
            userId.Value,
            session,
            selectedTickets,
            ticketFinalPrices,
            warnings,
            ct);

        if (goldUpgrade.IsFailure)
        {
            return Result.Failure<CheckoutPreviewDto>(goldUpgrade.Error);
        }

        var amountAfterGoldUpgrade = ticketFinalPrices.Values.Sum();

        var loyaltyPoints = await BuildLoyaltyPointsPreviewAsync(
            request.UseLoyaltyPoints,
            request.RequestedLoyaltyPoints,
            userId.Value,
            session.IsLoyaltyPaymentAllowed,
            amountAfterGoldUpgrade,
            warnings,
            ct);

        if (loyaltyPoints.IsFailure)
        {
            return Result.Failure<CheckoutPreviewDto>(loyaltyPoints.Error);
        }

        var finalAmountToPay = loyaltyPoints.Value.Applied
            ? loyaltyPoints.Value.AmountToPay
            : amountAfterGoldUpgrade;

        var canCheckout = CanCheckoutWithSelectedOptions(
            request.ApplyGoldUpgrade,
            goldUpgrade.Value,
            request.UseLoyaltyPoints && request.RequestedLoyaltyPoints != 0,
            loyaltyPoints.Value);

        var quoteBaseline = existingOrder?.BookingDate ?? DateTime.UtcNow;
        var candidateExpiry = quoteBaseline.AddMinutes(15);
        var expiresAtUtc = candidateExpiry < session.StartTime ? candidateExpiry : session.StartTime;

        var quote = CheckoutQuote.Create(
            userId.Value,
            existingOrder?.Id,
            sessionId,
            seatIds,
            request.ApplyGoldUpgrade,
            request.UseLoyaltyPoints,
            Currency,
            originalAmount,
            goldUpgrade.Value.Applied ? goldUpgrade.Value.DiscountAmount : 0m,
            goldUpgrade.Value.Applied ? goldUpgrade.Value.SeatId : null,
            amountAfterGoldUpgrade,
            loyaltyPoints.Value.Applied ? loyaltyPoints.Value.PointsToDeduct : 0,
            loyaltyPoints.Value.Applied ? loyaltyPoints.Value.DiscountAmount : 0m,
            finalAmountToPay,
            canCheckout,
            expiresAtUtc,
            requestedLoyaltyPoints: request.RequestedLoyaltyPoints);

        context.CheckoutQuotes.Add(quote);
        await context.SaveChangesAsync(ct);

        var ticketDtos = selectedTickets
            .Select(t => new CheckoutTicketPreviewDto(
                t.SeatId,
                t.SeatType,
                t.OriginalPrice,
                ticketFinalPrices[t.SeatId],
                t.OriginalPrice - ticketFinalPrices[t.SeatId],
                ticketFinalPrices[t.SeatId] < t.OriginalPrice))
            .ToList();

        return Result.Success(new CheckoutPreviewDto(
            Currency,
            canCheckout,
            originalAmount,
            amountAfterGoldUpgrade,
            finalAmountToPay,
            originalAmount - finalAmountToPay,
            goldUpgrade.Value,
            loyaltyPoints.Value,
            ticketDtos,
            warnings,
            quote.Id,
            existingOrder?.Id.Value,
            quote.PolicyVersion,
            quote.ExpiresAtUtc));
    }

    private List<SelectedTicketPreview> BuildSelectedTickets(
        IReadOnlyCollection<Guid> orderedSeatIds,
        IReadOnlyCollection<Seat> seats,
        Session session,
        IReadOnlyDictionary<Guid, decimal>? reservedTicketPrices = null,
        IReadOnlyDictionary<Guid, decimal?>? reservedStandardPrices = null)
    {
        var seatsById = seats.ToDictionary(s => s.Id.Value);
        var priceCache = new Dictionary<EntityId<SeatType>, decimal>();
        var result = new List<SelectedTicketPreview>(orderedSeatIds.Count);

        foreach (var seatId in orderedSeatIds)
        {
            var seat = seatsById[seatId];
            decimal price;
            if (reservedTicketPrices is not null && reservedTicketPrices.TryGetValue(seatId, out var snapshotPrice))
            {
                price = snapshotPrice;
            }
            else if (!priceCache.TryGetValue(seat.SeatTypeId, out price))
            {
                price = priceCalculator is IS4PriceCalculator s4
                    ? s4.CalculateTicketPrice(
                        session.Pricing!, seat.SeatTypeId, session.StartTime,
                        session.FormatTechnology?.Name, session.EventType, session.Hall?.Cinema?.TimeZone).TotalPrice
                    : priceCalculator.CalculatePrice(session.Pricing!, seat.SeatTypeId, session.StartTime);
                priceCache[seat.SeatTypeId] = price;
            }

            decimal? standardSnap = reservedStandardPrices is not null && reservedStandardPrices.TryGetValue(seatId, out var std)
                ? std
                : null;

            result.Add(new SelectedTicketPreview(
                seat.Id.Value,
                seatTypeProvider.GetName(seat.SeatTypeId),
                price,
                standardSnap));
        }

        return result;
    }

    private async Task<Result<CheckoutGoldUpgradePreviewDto>> BuildGoldUpgradePreviewAsync(
        bool requested,
        Guid userId,
        Session session,
        IReadOnlyCollection<SelectedTicketPreview> selectedTickets,
        Dictionary<Guid, decimal> ticketFinalPrices,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!requested)
        {
            return Result.Success(new CheckoutGoldUpgradePreviewDto(false, false, false, 0m, null, null, null, null, null));
        }

        LoyaltyProfileDto profile;
        try
        {
            profile = await loyaltyService.GetUserLoyaltyProfileAsync(userId, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Loyalty service unavailable while previewing GOLD upgrade for User {UserId}", userId);
            return Result.Failure<CheckoutGoldUpgradePreviewDto>(
                new Error("Loyalty.Unavailable", "Loyalty service is currently unavailable."));
        }

        if (!profile.GoldUpgradeAvailable)
        {
            var (reasonCode, reason) = ResolveUnavailableGoldUpgradeReason(profile);
            warnings.Add(reason);
            return Result.Success(new CheckoutGoldUpgradePreviewDto(
                true,
                false,
                false,
                0m,
                null,
                null,
                null,
                reasonCode,
                reason));
        }

        var quoteResult = await goldUpgradePricingService.CalculateAsync(
            session,
            selectedTickets
                .Select(t => new GoldUpgradeTicketPrice(t.SeatId, t.OriginalPrice, t.StandardPriceSnapshot))
                .ToList(),
            ct);

        if (quoteResult.IsFailure)
        {
            return Result.Failure<CheckoutGoldUpgradePreviewDto>(quoteResult.Error);
        }

        var quote = quoteResult.Value;
        if (!quote.IsApplied || quote.SeatId is null || quote.PriceAfter is null)
        {
            var reason = quote.Reason ?? "No selected ticket can use GOLD upgrade.";
            warnings.Add(reason);
            return Result.Success(new CheckoutGoldUpgradePreviewDto(
                true,
                false,
                false,
                0m,
                null,
                null,
                null,
                CheckoutPreviewReasonCodes.GoldUpgradeNoEligibleTicket,
                reason));
        }

        ticketFinalPrices[quote.SeatId.Value] = quote.PriceAfter.Value;

        return Result.Success(new CheckoutGoldUpgradePreviewDto(
            true,
            true,
            true,
            quote.DiscountAmount,
            quote.SeatId,
            quote.PriceBefore,
            quote.PriceAfter,
            null,
            null));
    }

    private async Task<Result<CheckoutLoyaltyPointsPreviewDto>> BuildLoyaltyPointsPreviewAsync(
        bool requested,
        int? requestedPoints,
        Guid userId,
        bool isLoyaltyPaymentAllowed,
        decimal amountAfterGoldUpgrade,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!requested || requestedPoints == 0)
        {
            return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                requested,
                false,
                false,
                0,
                0m,
                amountAfterGoldUpgrade,
                null,
                null));
        }

        if (requestedPoints < 0)
        {
            const string reason = "Requested loyalty points must be non-negative.";
            warnings.Add(reason);
            return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                true, false, false, 0, 0m, amountAfterGoldUpgrade,
                CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance, reason));
        }

        if (!isLoyaltyPaymentAllowed)
        {
            const string reason = "Loyalty points cannot be used for this session.";
            warnings.Add(reason);
            return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                true,
                false,
                false,
                0,
                0m,
                amountAfterGoldUpgrade,
                CheckoutPreviewReasonCodes.LoyaltyPointsNotAllowedForSession,
                reason));
        }

        try
        {
            var (isAllowed, maxPoints, maxAmountToPay) =
                await loyaltyService.CalculateDiscountAsync(userId, amountAfterGoldUpgrade, ct);

            if (!isAllowed || maxPoints <= 0)
            {
                const string reason = "Not enough loyalty points to apply a discount.";
                warnings.Add(reason);
                return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                    true,
                    false,
                    false,
                    0,
                    0m,
                    amountAfterGoldUpgrade,
                    CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance,
                    reason));
            }

            if (requestedPoints.HasValue)
            {
                var minPoints = _policy.EffectiveMinimumLoyaltyPoints;
                if (requestedPoints.Value < minPoints || requestedPoints.Value > maxPoints)
                {
                    var reason = $"Selected points ({requestedPoints.Value}) must be between {minPoints} and {maxPoints}.";
                    warnings.Add(reason);
                    return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                        true, false, false, 0, 0m, amountAfterGoldUpgrade,
                        CheckoutPreviewReasonCodes.LoyaltyPointsInsufficientBalance, reason));
                }

                var chosen = requestedPoints.Value;
                return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                    true, true, true, chosen, chosen, amountAfterGoldUpgrade - chosen, null, null));
            }

            return Result.Success(new CheckoutLoyaltyPointsPreviewDto(
                true,
                true,
                true,
                maxPoints,
                maxPoints,
                maxAmountToPay,
                null,
                null));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Loyalty service unavailable while previewing discount for User {UserId}", userId);
            return Result.Failure<CheckoutLoyaltyPointsPreviewDto>(
                new Error("Loyalty.Unavailable", "Loyalty service is currently unavailable."));
        }
    }

    private static bool CanCheckoutWithSelectedOptions(
        bool goldRequested,
        CheckoutGoldUpgradePreviewDto goldUpgrade,
        bool loyaltyPointsRequested,
        CheckoutLoyaltyPointsPreviewDto loyaltyPoints)
    {
        if (goldRequested && !goldUpgrade.Applied)
        {
            return false;
        }

        if (loyaltyPointsRequested && !loyaltyPoints.Applied)
        {
            return false;
        }

        return true;
    }

    private static (string ReasonCode, string Reason) ResolveUnavailableGoldUpgradeReason(LoyaltyProfileDto profile)
    {
        if (!IsGoldTier(profile.Tier))
        {
            return (
                CheckoutPreviewReasonCodes.GoldUpgradeRequiresGoldTier,
                "GOLD upgrade is available only for GOLD tier users.");
        }

        return (
            CheckoutPreviewReasonCodes.GoldUpgradeAlreadyUsedThisMonth,
            "GOLD upgrade has already been used this month.");
    }

    private static bool IsGoldTier(string tier)
    {
        return tier.Equals("GOLD", StringComparison.OrdinalIgnoreCase)
               || tier.Equals("TIER_GOLD", StringComparison.OrdinalIgnoreCase)
               || tier.Equals("TierGold", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record SelectedTicketPreview(
        Guid SeatId,
        string SeatType,
        decimal OriginalPrice,
        decimal? StandardPriceSnapshot = null);
}
