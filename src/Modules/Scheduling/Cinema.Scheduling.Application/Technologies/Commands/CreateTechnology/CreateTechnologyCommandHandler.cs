using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Technologies.Commands.CreateTechnology;

public class CreateTechnologyCommandHandler(IApplicationDbContext context) 
    : IRequestHandler<CreateTechnologyCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateTechnologyCommand request, CancellationToken ct)
    {
        var normalizedName = request.Name.Trim();
        var exists = await context.Technologies
            .AnyAsync(t => t.Name.ToLower() == normalizedName.ToLower(), ct);

        if (exists)
        {
            return Result.Failure<Guid>(new Error("Technology.Exists", $"Technology '{normalizedName}' already exists."));
        }

        if (string.IsNullOrWhiteSpace(request.Type) || !TechnologyTypes.Allowed.Contains(request.Type.Trim()))
        {
            return Result.Failure<Guid>(new Error("Technology.InvalidType", "Technology type must be VIDEO_FORMAT, PROJECTION, or AUDIO."));
        }

        var id = EntityId<Technology>.New();
        
        var technology = Technology.New(id, normalizedName, request.Type);

        context.Technologies.Add(technology);
        await context.SaveChangesAsync(ct);

        return Result.Success(id.Value);
    }
}