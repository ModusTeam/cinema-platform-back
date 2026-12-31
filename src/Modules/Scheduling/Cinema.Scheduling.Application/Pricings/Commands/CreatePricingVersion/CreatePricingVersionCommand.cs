using Cinema.Application.Common.Interfaces;
using Cinema.Application.Pricings.Dtos;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Pricings.Commands.CreatePricingVersion;

public record CreatePricingVersionCommand(
    Guid SourcePricingId,
    string? Name = null,
    decimal? Format3DSurcharge = null,
    decimal? PremiereSurcharge = null,
    decimal? SpecialEventSurcharge = null,
    List<SetPricingRuleDto>? Rules = null
) : IRequest<Result<Guid>>;

public class CreatePricingVersionCommandHandler(IApplicationDbContext context)
    : IRequestHandler<CreatePricingVersionCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreatePricingVersionCommand request, CancellationToken ct)
    {
        var sourceId = new EntityId<Pricing>(request.SourcePricingId);
        var source = await context.Pricings
            .Include(p => p.PricingItems)
            .FirstOrDefaultAsync(p => p.Id == sourceId, ct);

        if (source is null)
            return Result.Failure<Guid>(new Error("Pricing.NotFound", "Source pricing plan not found."));

        var nextId = EntityId<Pricing>.New();
        var nextVersion = source.CreateNextVersion(
            nextId,
            request.Name,
            request.Format3DSurcharge,
            request.PremiereSurcharge,
            request.SpecialEventSurcharge);

        var itemsToAdd = new List<PricingItem>();
        if (request.Rules is not null)
        {
            for (int i = 0; i < request.Rules.Count; i++)
            {
                var a = request.Rules[i];
                if (a.Price <= 0)
                    return Result.Failure<Guid>(new Error("Pricing.Validation", "Price must be greater than zero."));
                if (a.StartTime.HasValue != a.EndTime.HasValue)
                    return Result.Failure<Guid>(new Error("Pricing.Validation", "StartTime and EndTime must be specified together or both omitted."));

                for (int j = i + 1; j < request.Rules.Count; j++)
                {
                    var b = request.Rules[j];
                    if (a.SeatTypeId == b.SeatTypeId &&
                        a.DayOfWeek == b.DayOfWeek &&
                        PricingItem.TimeWindowsOverlap(a.StartTime, a.EndTime, b.StartTime, b.EndTime))
                    {
                        return Result.Failure<Guid>(new Error("Pricing.Conflict",
                            "Pricing version rules contain overlapping time windows for the same seat type and day."));
                    }
                }

                itemsToAdd.Add(PricingItem.New(
                    EntityId<PricingItem>.New(),
                    a.Price,
                    nextId,
                    new EntityId<SeatType>(a.SeatTypeId),
                    a.DayOfWeek,
                    a.StartTime,
                    a.EndTime));
            }
        }
        else if (source.PricingItems is not null)
        {
            foreach (var existing in source.PricingItems)
            {
                itemsToAdd.Add(PricingItem.New(
                    EntityId<PricingItem>.New(),
                    existing.Price,
                    nextId,
                    existing.SeatTypeId,
                    existing.DayOfWeek,
                    existing.StartTime,
                    existing.EndTime));
            }
        }

        context.Pricings.Add(nextVersion);
        context.PricingItems.AddRange(itemsToAdd);
        await context.SaveChangesAsync(ct);

        return Result.Success(nextId.Value);
    }
}
