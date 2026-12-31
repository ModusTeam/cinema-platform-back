using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Orders.Services;

public class GoldUpgradePricingService(
    IApplicationDbContext context,
    IPriceCalculator priceCalculator) : IGoldUpgradePricingService
{
    private const string StandardSeatTypeName = "STANDARD";
    private const string NoEligibleTicketReason = "Select at least one premium or VIP seat to apply GOLD upgrade.";

    public async Task<Result<GoldUpgradePricingQuote>> CalculateAsync(
        Session session,
        IReadOnlyCollection<GoldUpgradeTicketPrice> tickets,
        CancellationToken ct = default)
    {
        var snapshotBasePrices = tickets
            .Where(t => t.StandardPriceSnapshot.HasValue && t.StandardPriceSnapshot.Value > 0m)
            .Select(t => t.StandardPriceSnapshot!.Value)
            .Distinct()
            .ToList();

        Result<decimal> basePriceResult;
        if (snapshotBasePrices.Count == 1)
        {
            // S4 #30-31: preserve the frozen Standard comparison base captured at reservation time.
            basePriceResult = Result.Success(snapshotBasePrices[0]);
        }
        else
        {
            var standardSeatType = await context.SeatTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(st => st.Name.ToUpper() == StandardSeatTypeName, ct);

            basePriceResult = ResolveBasePrice(session, standardSeatType);
        }

        if (basePriceResult.IsFailure)
        {
            return Result.Failure<GoldUpgradePricingQuote>(basePriceResult.Error);
        }

        var basePrice = basePriceResult.Value;
        // S4 #18-19: largest positive difference over Standard, deterministic SeatId tie-break.
        var ticketToUpgrade = tickets
            .Where(t => t.Price > basePrice)
            .OrderByDescending(t => t.Price - basePrice)
            .ThenBy(t => t.SeatId)
            .FirstOrDefault();

        if (ticketToUpgrade is null)
        {
            return Result.Success(new GoldUpgradePricingQuote(
                false,
                basePrice,
                0m,
                null,
                null,
                null,
                NoEligibleTicketReason));
        }

        return Result.Success(new GoldUpgradePricingQuote(
            true,
            basePrice,
            decimal.Round(ticketToUpgrade.Price - basePrice, 2, MidpointRounding.AwayFromZero),
            ticketToUpgrade.SeatId,
            ticketToUpgrade.Price,
            basePrice,
            null));
    }

    private Result<decimal> ResolveBasePrice(Session session, SeatType? standardSeatType)
    {
        // S4 #22: without a valid Standard price, GOLD upgrade is unavailable (no fallback to cheapest other category).
        if (session.Pricing is null || standardSeatType is null)
        {
            return Result.Failure<decimal>(new Error(
                "Order.StandardPriceNotFound",
                "Standard seat price is not configured for this session; GOLD upgrade is unavailable."));
        }

        var standardPrice = TryCalculateStandardPrice(session, standardSeatType.Id);
        if (standardPrice.IsFailure)
            return standardPrice;

        if (standardPrice.Value <= 0m)
        {
            return Result.Failure<decimal>(new Error(
                "Order.StandardPriceNotFound",
                "Standard seat price is invalid; GOLD upgrade is unavailable."));
        }

        return Result.Success(standardPrice.Value);
    }

    private Result<decimal> TryCalculateStandardPrice(Session session, EntityId<SeatType> standardSeatTypeId)
    {
        try
        {
            if (priceCalculator is IS4PriceCalculator s4)
            {
                var breakdown = s4.CalculateTicketPrice(
                    session.Pricing!,
                    standardSeatTypeId,
                    session.StartTime,
                    session.FormatTechnology?.Name,
                    session.EventType,
                    session.Hall?.Cinema?.TimeZone);
                return Result.Success(breakdown.TotalPrice);
            }

            return Result.Success(priceCalculator.CalculatePrice(session.Pricing!, standardSeatTypeId, session.StartTime));
        }
        catch (PricingConflictException)
        {
            return Result.Failure<decimal>(new Error(
                "Pricing.Conflict",
                "Conflicting Standard tariff rules prevent GOLD upgrade calculation."));
        }
        catch (PriceNotConfiguredException)
        {
            return Result.Failure<decimal>(new Error(
                "Order.StandardPriceNotFound",
                "Standard seat price is not configured for this session; GOLD upgrade is unavailable."));
        }
    }
}