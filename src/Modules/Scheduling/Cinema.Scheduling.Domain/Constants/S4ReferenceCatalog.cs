using Cinema.Domain.Common;
using Cinema.Domain.Entities;

namespace Cinema.Domain.Constants;

public record S4TariffSlot(
    bool IsPeakDay,
    TimeSpan StartTime,
    TimeSpan EndTime,
    decimal StandardPrice,
    decimal PremiumPrice,
    decimal VipPrice);

public static class S4ReferenceCatalog
{
    public const string Currency = "UAH";
    public const decimal Format3DSurcharge = 40m;
    public const decimal PremiereSurcharge = 50m;
    public const decimal SpecialEventSurcharge = 70m;
    public const int ActiveModeMinPoints = 75;
    public const int TargetModeMinPoints = 25;

    public static readonly DayOfWeek[] WeekdayDays =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday
    ];

    public static readonly DayOfWeek[] PeakDays =
    [
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    /// <summary>
    /// Exact 8 time-of-day rows × 3 seat categories = 24 base tariff prices from spec S4.
    /// Half-open intervals [StartTime, EndTime); night slot [23:00, 06:00) crosses midnight.
    /// </summary>
    public static readonly IReadOnlyList<S4TariffSlot> BaselineSlots =
    [
        // Weekdays: Mon–Thu
        new(false, new(6, 0, 0),  new(12, 0, 0), 120m, 170m, 240m),
        new(false, new(12, 0, 0), new(18, 0, 0), 160m, 220m, 300m),
        new(false, new(18, 0, 0), new(23, 0, 0), 200m, 270m, 360m),
        new(false, new(23, 0, 0), new(6, 0, 0),  150m, 210m, 280m),
        // Peak days: Fri–Sun
        new(true,  new(6, 0, 0),  new(12, 0, 0), 150m, 210m, 280m),
        new(true,  new(12, 0, 0), new(18, 0, 0), 190m, 260m, 340m),
        new(true,  new(18, 0, 0), new(23, 0, 0), 230m, 310m, 400m),
        new(true,  new(23, 0, 0), new(6, 0, 0),  180m, 240m, 320m),
    ];

    public static List<PricingItem> BuildBaselinePricingItems(
        EntityId<Pricing> pricingId,
        EntityId<SeatType> standardId,
        EntityId<SeatType> premiumId,
        EntityId<SeatType> vipId,
        Func<DayOfWeek, TimeSpan, EntityId<SeatType>, EntityId<PricingItem>>? idFactory = null)
    {
        var anchorDate = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new List<PricingItem>();
        foreach (var slot in BaselineSlots)
        {
            var days = slot.IsPeakDay ? PeakDays : WeekdayDays;
            var startDt = anchorDate.Add(slot.StartTime);
            var endDt = anchorDate.Add(slot.EndTime);
            foreach (var day in days)
            {
                items.Add(PricingItem.New(
                    idFactory?.Invoke(day, slot.StartTime, standardId) ?? EntityId<PricingItem>.New(),
                    slot.StandardPrice, pricingId, standardId, day, startDt, endDt));
                items.Add(PricingItem.New(
                    idFactory?.Invoke(day, slot.StartTime, premiumId) ?? EntityId<PricingItem>.New(),
                    slot.PremiumPrice, pricingId, premiumId, day, startDt, endDt));
                items.Add(PricingItem.New(
                    idFactory?.Invoke(day, slot.StartTime, vipId) ?? EntityId<PricingItem>.New(),
                    slot.VipPrice, pricingId, vipId, day, startDt, endDt));
            }
        }
        return items;
    }
}
