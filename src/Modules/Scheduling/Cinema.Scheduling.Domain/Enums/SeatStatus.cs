namespace Cinema.Domain.Enums;

public enum SeatStatus
{
    Active = 1,
    Maintenance = 2,
    [Obsolete("Per-session seat reservation state is tracked via Tickets and SeatLocks, not physical SeatStatus.")]
    Reserved = 3
}