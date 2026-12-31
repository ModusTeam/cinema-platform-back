using FluentValidation;
using Cinema.Application.AdminLoyalty.Queries;

namespace Cinema.Application.AdminLoyalty.Validators
{
    public class GetAdminUsersQueryValidator : AbstractValidator<GetAdminUsersQuery>
    {
        public GetAdminUsersQueryValidator()
        {
            RuleFor(x => x.Limit)
                .InclusiveBetween(1, 100)
                .WithMessage("Limit must be between 1 and 100.");

            RuleFor(x => x.Skip)
                .GreaterThanOrEqualTo(0)
                .WithMessage("Skip cannot be negative.");

            RuleFor(x => x.TierFilter)
                .Must(tier => tier?.Trim().ToUpperInvariant() is null or "" or "BRONZE" or "SILVER" or "GOLD")
                .WithMessage("TierFilter must be BRONZE, SILVER or GOLD.");
        }
    }
}
