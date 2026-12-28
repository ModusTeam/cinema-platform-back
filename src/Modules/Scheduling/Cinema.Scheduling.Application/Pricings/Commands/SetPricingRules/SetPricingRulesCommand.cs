using Cinema.Application.Common.Interfaces;
using Cinema.Application.Pricings.Dtos;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Pricings.Commands.SetPricingRules;

public record SetPricingRulesCommand(Guid PricingId, List<SetPricingRuleDto> Rules) : IRequest<Result>;

public class SetPricingRulesCommandHandler(IApplicationDbContext context) 
    : IRequestHandler<SetPricingRulesCommand, Result>
{
    public async Task<Result> Handle(SetPricingRulesCommand request, CancellationToken ct)
    {
        var pricingId = new EntityId<Pricing>(request.PricingId);

        var pricing = await context.Pricings
            .Include(p => p.PricingItems)
            .FirstOrDefaultAsync(p => p.Id == pricingId, ct);

        if (pricing == null)
            return Result.Failure(new Error("Pricing.NotFound", "Pricing policy not found"));

        // S4 #9: reject conflicting / overlapping rules in the submitted set before writing.
        for (int i = 0; i < request.Rules.Count; i++)
        {
            var a = request.Rules[i];
            if (a.Price <= 0)
                return Result.Failure(new Error("Pricing.Validation", "Price must be greater than zero."));
            if (a.StartTime.HasValue != a.EndTime.HasValue)
                return Result.Failure(new Error("Pricing.Validation", "StartTime and EndTime must be specified together or both omitted."));

            for (int j = i + 1; j < request.Rules.Count; j++)
            {
                var b = request.Rules[j];
                if (a.SeatTypeId == b.SeatTypeId &&
                    a.DayOfWeek == b.DayOfWeek &&
                    PricingItem.TimeWindowsOverlap(a.StartTime, a.EndTime, b.StartTime, b.EndTime))
                {
                    return Result.Failure(new Error("Pricing.Conflict",
                        "Submitted pricing rules contain overlapping time windows for the same seat type and day."));
                }
            }
        }

        foreach (var rule in request.Rules)
        {
            var seatTypeId = new EntityId<SeatType>(rule.SeatTypeId);

            var existingItem = pricing.PricingItems?.FirstOrDefault(pi => 
                pi.DayOfWeek == rule.DayOfWeek && 
                pi.SeatTypeId == seatTypeId &&
                pi.StartTime == rule.StartTime &&
                pi.EndTime == rule.EndTime);

            if (existingItem != null)
            {
                existingItem.UpdatePrice(rule.Price); 
            }
            else
            {
                var overlappingExisting = pricing.PricingItems?.FirstOrDefault(pi =>
                    pi.DayOfWeek == rule.DayOfWeek &&
                    pi.SeatTypeId == seatTypeId &&
                    PricingItem.TimeWindowsOverlap(pi.StartTime, pi.EndTime, rule.StartTime, rule.EndTime));
                if (overlappingExisting != null)
                {
                    return Result.Failure(new Error("Pricing.Conflict",
                        "Pricing rule overlaps an existing time window for the same seat type and day."));
                }

                var newItem = PricingItem.New(
                    EntityId<PricingItem>.New(),
                    rule.Price,
                    pricingId,
                    seatTypeId,
                    rule.DayOfWeek,
                    rule.StartTime,
                    rule.EndTime
                );
                context.PricingItems.Add(newItem);
            }
        }

        await context.SaveChangesAsync(ct);
        return Result.Success();
    }
}
