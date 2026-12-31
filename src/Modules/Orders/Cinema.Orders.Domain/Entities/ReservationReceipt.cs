using Cinema.Domain.Common;

namespace Cinema.Domain.Entities;

public sealed class ReservationReceipt
{
    public required Guid UserId { get; init; }
    public required string RequestId { get; init; }
    public required Guid SessionId { get; init; }
    public required Guid[] SeatIds { get; init; }
    public required EntityId<Order> OrderId { get; init; }
    public required decimal TotalAmount { get; init; }
    public required string Status { get; init; }
}
