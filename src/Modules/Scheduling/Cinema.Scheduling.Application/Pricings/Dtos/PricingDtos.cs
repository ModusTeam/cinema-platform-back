using Cinema.Domain.Enums;

namespace Cinema.Application.Pricings.Dtos;

public record PricingDto(
    Guid Id,
    string Name,
    int Version = 1,
    bool IsActive = true,
    decimal Format3DSurcharge = 0m,
    decimal PremiereSurcharge = 0m,
    decimal SpecialEventSurcharge = 0m);

public record PricingItemDto(
    Guid Id,
    DayOfWeek? DayOfWeek,
    Guid SeatTypeId,
    string SeatTypeName,
    decimal Price,
    DateTime? StartTime = null,
    DateTime? EndTime = null
);

public record PricingDetailsDto(
    Guid Id, 
    string Name, 
    List<PricingItemDto> Items,
    int Version = 1,
    bool IsActive = true,
    decimal Format3DSurcharge = 0m,
    decimal PremiereSurcharge = 0m,
    decimal SpecialEventSurcharge = 0m
);

public record SetPricingRuleDto(
    DayOfWeek? DayOfWeek,
    Guid SeatTypeId,
    decimal Price,
    DateTime? StartTime = null,
    DateTime? EndTime = null
);

public record PricingLookupDto(Guid Id, string Name, int Version = 1);