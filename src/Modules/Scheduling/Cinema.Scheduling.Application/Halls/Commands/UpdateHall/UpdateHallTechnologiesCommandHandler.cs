using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Halls.Commands.UpdateHall;

public class UpdateHallTechnologiesCommandHandler(IApplicationDbContext context) 
    : IRequestHandler<UpdateHallTechnologiesCommand, Result>
{
    public async Task<Result> Handle(UpdateHallTechnologiesCommand request, CancellationToken cancellationToken)
    {
        var hallId = new EntityId<Hall>(request.HallId);
        var distinctIds = request.TechnologyIds.Distinct().ToList();
        var techIdsToSet = distinctIds.Select(id => new EntityId<Technology>(id)).ToList();

        async Task<Result> ExecuteCoreAsync()
        {
            var hall = await context.Halls
                .Include(h => h.Technologies)
                .FirstOrDefaultAsync(h => h.Id == hallId, cancellationToken);

            if (hall == null) 
                return Result.Failure(new Error("Hall.NotFound", "Hall not found"));

            if (techIdsToSet.Count > 0)
            {
                var existingCount = await context.Technologies
                    .CountAsync(t => techIdsToSet.Contains(t.Id), cancellationToken);

                if (existingCount != techIdsToSet.Count)
                    return Result.Failure(new Error("Technology.NotFound", "Invalid technology IDs provided."));
            }

            // S2 rule: removing hall equipment must not leave any active/planned session with an unsupported screening format.
            var requiredFormatIds = await context.Sessions
                .AsNoTracking()
                .Where(s => s.HallId == hallId &&
                            s.Status != SessionStatus.Cancelled &&
                            s.Status != SessionStatus.Ended &&
                            s.FormatTechnologyId != null)
                .Select(s => s.FormatTechnologyId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            var newTechSet = new HashSet<EntityId<Technology>>(techIdsToSet);
            if (requiredFormatIds.Any(requiredId => !newTechSet.Contains(requiredId)))
            {
                return Result.Failure(new Error(
                    "Hall.TechnologyInUseBySessions",
                    "Cannot remove a video format technology required by planned or active sessions in this hall."));
            }

            hall.UpdateTechnologies(techIdsToSet);
            await context.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }

        if (!context.Database.IsRelational())
            return await ExecuteCoreAsync();

        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.BeginHallTransactionAsync(hallId, cancellationToken);
            try
            {
                var result = await ExecuteCoreAsync();
                if (result.IsSuccess)
                    await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch
            {
                context.ClearChangeTracker();
                throw;
            }
        });
    }
}