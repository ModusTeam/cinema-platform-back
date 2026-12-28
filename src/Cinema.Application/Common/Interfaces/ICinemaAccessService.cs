using Cinema.Domain.Common;
using Cinema.Domain.Entities;

namespace Cinema.Application.Common.Interfaces;

public interface ICinemaAccessService
{
    Task<bool> CanAccessCinemaAsync(Guid? userId, bool isAdmin, EntityId<CinemaVenue>? cinemaId, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetAssignedCinemaIdsAsync(Guid userId, CancellationToken ct = default);
}
