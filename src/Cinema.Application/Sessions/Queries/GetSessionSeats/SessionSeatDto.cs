using System.Text.Json.Serialization;
using Cinema.Domain.Common;
using Cinema.Domain.Enums;

namespace Cinema.Application.Sessions.Queries.GetSessionSeats;

public record SessionSeatsVm(
    Guid SessionId,
    Guid HallId,
    string MovieTitle,
    DateTime StartTime,
    List<SeatDto> Seats
)
{
    public int PhysicalCapacity { get; init; }
    public int ServiceableCapacity { get; init; }
    public int MaintenanceSeatCount { get; init; }
    public int AvailableSeatCount { get; init; }
    public int LockedSeatCount { get; init; }
    public int ReservedSeatCount { get; init; }
    public int SoldSeatCount { get; init; }
}

public record SeatDto(
    Guid Id,
    int Row,
    int Number,
    string RowLabel,
    int GridX,
    int GridY,
    string Type,
    decimal Price,
    bool IsAvailable,
    bool IsSold,
    bool IsLocked
)
{
    public bool IsLockedByCurrentUser { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PhysicalStatus { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AvailabilityStatus { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsReserved { get; init; }
}
