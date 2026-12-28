using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Exceptions;

namespace Cinema.Infrastructure.Services;

public class PriceCalculator : IS4PriceCalculator
{
    public decimal CalculatePrice(
        Pricing pricing,
        EntityId<SeatType> seatTypeId,
        DateTime sessionStartTime)
        => CalculateTicketPrice(pricing, seatTypeId, sessionStartTime).TotalPrice;

    public TicketPriceBreakdown CalculateTicketPrice(
        Pricing pricing,
        EntityId<SeatType> seatTypeId,
        DateTime sessionStartTimeUtc,
        string? formatName = null,
        string? eventType = null,
        string? cinemaTimeZone = null)
    {
        var relevantItems = pricing.PricingItems?
            .Where(pi => pi.SeatTypeId == seatTypeId)
            .ToList();

        if (relevantItems == null || relevantItems.Count == 0)
            throw new PriceNotConfiguredException(pricing.Name, seatTypeId.ToString(), sessionStartTimeUtc);

        DateTime localStart = ConvertToLocalTime(sessionStartTimeUtc, cinemaTimeZone);
        var requestTime = localStart.TimeOfDay;
        var requestDay = localStart.DayOfWeek;

        var matching = relevantItems
            .Where(item => item.DayOfWeek == null || item.DayOfWeek == requestDay)
            .Where(item => item.IsTimeApplicable(requestTime))
            .ToList();

        if (matching.Count == 0)
            throw new PriceNotConfiguredException(pricing.Name, seatTypeId.ToString(), sessionStartTimeUtc);

        // Select highest specificity: (has DayOfWeek, has TimeWindow)
        var maxDaySpecificity = matching.Any(m => m.DayOfWeek.HasValue);
        var dayScoped = maxDaySpecificity
            ? matching.Where(m => m.DayOfWeek.HasValue).ToList()
            : matching;

        var maxTimeSpecificity = dayScoped.Any(m => m.StartTime.HasValue && m.EndTime.HasValue);
        var bestMatches = maxTimeSpecificity
            ? dayScoped.Where(m => m.StartTime.HasValue && m.EndTime.HasValue).ToList()
            : dayScoped;

        // S4 #9 & #34: conflicting tariff rules must be rejected rather than silently picking one.
        if (bestMatches.Count > 1)
            throw new PricingConflictException(pricing.Name, seatTypeId.ToString(), sessionStartTimeUtc);

        var basePrice = decimal.Round(bestMatches[0].Price, 2, MidpointRounding.AwayFromZero);
        if (basePrice <= 0m)
            throw new PriceNotConfiguredException(pricing.Name, seatTypeId.ToString(), sessionStartTimeUtc);

        var formatSurcharge = ResolveFormatSurcharge(pricing, formatName);
        var eventSurcharge = ResolveEventSurcharge(pricing, eventType);
        var total = decimal.Round(basePrice + formatSurcharge + eventSurcharge, 2, MidpointRounding.AwayFromZero);

        return new TicketPriceBreakdown(basePrice, formatSurcharge, eventSurcharge, total, pricing.Version);
    }

    private static DateTime ConvertToLocalTime(DateTime sessionStartTime, string? cinemaTimeZone)
    {
        if (string.IsNullOrWhiteSpace(cinemaTimeZone))
            return sessionStartTime;

        var tz = TimeZoneInfo.FindSystemTimeZoneById(cinemaTimeZone.Trim());
        var utc = sessionStartTime.Kind switch
        {
            DateTimeKind.Utc => sessionStartTime,
            DateTimeKind.Local => sessionStartTime.ToUniversalTime(),
            _ => DateTime.SpecifyKind(sessionStartTime, DateTimeKind.Utc)
        };
        return TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
    }

    private static decimal ResolveFormatSurcharge(Pricing pricing, string? formatName)
    {
        if (string.IsNullOrWhiteSpace(formatName)) return 0m;
        var normalized = formatName.Trim();
        if (string.Equals(normalized, "3D", StringComparison.OrdinalIgnoreCase))
            return decimal.Round(pricing.Format3DSurcharge, 2, MidpointRounding.AwayFromZero);
        return 0m;
    }

    private static decimal ResolveEventSurcharge(Pricing pricing, string? eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType)) return 0m;
        var normalized = eventType.Trim().ToUpperInvariant();
        return normalized switch
        {
            "PREMIERE" => decimal.Round(pricing.PremiereSurcharge, 2, MidpointRounding.AwayFromZero),
            "SPECIAL" => decimal.Round(pricing.SpecialEventSurcharge, 2, MidpointRounding.AwayFromZero),
            _ => 0m
        };
    }
}