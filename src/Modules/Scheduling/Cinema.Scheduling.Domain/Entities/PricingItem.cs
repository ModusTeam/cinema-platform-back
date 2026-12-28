using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public class PricingItem
{
    public EntityId<PricingItem> Id { get; }
    public decimal Price { get; private set; }
    public EntityId<Pricing> PricingId { get; private set; }
    public Pricing? Pricing { get; private set; }
    public EntityId<SeatType> SeatTypeId { get; private set; }
    public SeatType? SeatType { get; private set; }
    public DayOfWeek? DayOfWeek { get; private set; }
    public DateTime? StartTime { get; private set; }
    public DateTime? EndTime { get; private set; }

    private PricingItem(
        EntityId<PricingItem> id,
        decimal price,
        EntityId<Pricing> pricingId,
        EntityId<SeatType> seatTypeId,
        DayOfWeek? dayOfWeek,
        DateTime? startTime,
        DateTime? endTime)
    {
        Id = id;
        Price = price;
        PricingId = pricingId;
        SeatTypeId = seatTypeId;
        DayOfWeek = dayOfWeek;
        StartTime = startTime;
        EndTime = endTime;
    }

    public static PricingItem New(
        EntityId<PricingItem> id,
        decimal price,
        EntityId<Pricing> pricingId,
        EntityId<SeatType> seatTypeId,
        DayOfWeek? dayOfWeek,
        DateTime? startTime,
        DateTime? endTime)
    {
        if (price <= 0)
            throw new DomainException("Price must be greater than zero.");
        if (startTime.HasValue != endTime.HasValue)
            throw new DomainException("Both StartTime and EndTime must be specified together or both omitted.");
        return new(id, decimal.Round(price, 2, MidpointRounding.AwayFromZero), pricingId, seatTypeId, dayOfWeek, startTime, endTime);
    }
    
    public void UpdatePrice(decimal newPrice)
    {
        if (newPrice <= 0) throw new DomainException("Price must be greater than zero.");
        Price = decimal.Round(newPrice, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Evaluates half-open time window [Start, End). Night windows where Start > End wrap across midnight.
    /// </summary>
    public bool IsTimeApplicable(TimeSpan localTime)
    {
        if (!StartTime.HasValue || !EndTime.HasValue)
            return true;

        var start = StartTime.Value.TimeOfDay;
        var end = EndTime.Value.TimeOfDay;

        if (start == end)
            return true;

        if (start < end)
            return localTime >= start && localTime < end;

        return localTime >= start || localTime < end;
    }

    /// <summary>
    /// Returns true if two rules with the same SeatType and same DayOfWeek specificity overlap on any instant.
    /// Half-open intervals [06:00, 12:00) and [12:00, 18:00) are adjacent and do NOT overlap.
    /// </summary>
    public bool OverlapsWith(PricingItem other)
    {
        if (SeatTypeId != other.SeatTypeId) return false;
        if (DayOfWeek != other.DayOfWeek) return false;
        return SegmentsOverlap(ToLinearSegments(StartTime, EndTime), ToLinearSegments(other.StartTime, other.EndTime));
    }

    public static bool TimeWindowsOverlap(DateTime? startA, DateTime? endA, DateTime? startB, DateTime? endB)
        => SegmentsOverlap(ToLinearSegments(startA, endA), ToLinearSegments(startB, endB));

    private static (TimeSpan Start, TimeSpan End)[] ToLinearSegments(DateTime? startTime, DateTime? endTime)
    {
        if (!startTime.HasValue || !endTime.HasValue)
            return [(TimeSpan.Zero, TimeSpan.FromHours(24))];

        var s = startTime.Value.TimeOfDay;
        var e = endTime.Value.TimeOfDay;
        if (s == e)
            return [(TimeSpan.Zero, TimeSpan.FromHours(24))];
        if (s < e)
            return [(s, e)];

        return [(s, TimeSpan.FromHours(24)), (TimeSpan.Zero, e)];
    }

    private static bool SegmentsOverlap((TimeSpan Start, TimeSpan End)[] left, (TimeSpan Start, TimeSpan End)[] right)
    {
        foreach (var a in left)
        {
            foreach (var b in right)
            {
                if (a.Start < b.End && b.Start < a.End)
                    return true;
            }
        }
        return false;
    }
}