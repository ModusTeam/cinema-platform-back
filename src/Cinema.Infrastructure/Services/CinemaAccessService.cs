using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Infrastructure.Services;

public sealed class CinemaAccessService(IApplicationDbContext context) : ICinemaAccessService
{
    public async Task<bool> CanAccessCinemaAsync(
        Guid? userId,
        bool isAdmin,
        EntityId<CinemaVenue>? cinemaId,
        CancellationToken ct = default)
    {
        if (isAdmin) return true;
        if (!cinemaId.HasValue) return true; // Legacy unattached hall (D3 compatibility)
        if (!userId.HasValue || userId.Value == Guid.Empty) return false;

        return await context.UserCinemaAssignments
            .AsNoTracking()
            .AnyAsync(a => a.UserId == userId.Value && a.CinemaId == cinemaId.Value, ct);
    }

    public async Task<IReadOnlyList<Guid>> GetAssignedCinemaIdsAsync(Guid userId, CancellationToken ct = default)
    {
        return await context.UserCinemaAssignments
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .Select(a => a.CinemaId.Value)
            .ToListAsync(ct);
    }
}
