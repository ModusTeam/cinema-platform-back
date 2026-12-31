using Cinema.Domain.Common;

namespace Cinema.Domain.Entities;

public class UserCinemaAssignment
{
    public Guid UserId { get; private set; }
    public EntityId<CinemaVenue> CinemaId { get; private set; }
    public CinemaVenue? Cinema { get; private set; }
    public DateTime AssignedAtUtc { get; private set; }

    private UserCinemaAssignment() { }

    public static UserCinemaAssignment Create(Guid userId, EntityId<CinemaVenue> cinemaId, DateTime? assignedAtUtc = null)
        => new()
        {
            UserId = userId,
            CinemaId = cinemaId,
            AssignedAtUtc = assignedAtUtc ?? DateTime.UtcNow
        };
}
