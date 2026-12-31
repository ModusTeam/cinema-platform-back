using Cinema.Domain.Common;
using Cinema.Domain.Entities;

namespace Cinema.Application.Common.Interfaces;

public sealed record TicketPriceBreakdown(
    decimal BasePrice,
    decimal FormatSurcharge,
    decimal EventSurcharge,
    decimal TotalPrice,
    int PricingVersion);

public interface IPriceCalculator
{
    decimal CalculatePrice(
        Pricing pricing, 
        EntityId<SeatType> seatTypeId, 
        DateTime sessionStartTime);
}

public interface IS4PriceCalculator : IPriceCalculator
{
    TicketPriceBreakdown CalculateTicketPrice(
        Pricing pricing,
        EntityId<SeatType> seatTypeId,
        DateTime sessionStartTimeUtc,
        string? formatName = null,
        string? eventType = null,
        string? cinemaTimeZone = null);
}