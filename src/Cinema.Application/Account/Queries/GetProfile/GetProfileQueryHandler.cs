using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Account.Queries.GetProfile;

public class GetProfileQueryHandler(
    ICurrentUserService currentUser,
    ILoyaltyService loyaltyService,
    UserManager<User> userManager,
    IApplicationDbContext? context = null)
    : IRequestHandler<GetProfileQuery, Result<UserProfileDto>>
{
    public async Task<Result<UserProfileDto>> Handle(GetProfileQuery request, CancellationToken ct)
    {
        if (currentUser.UserId == null)
            return Result.Failure<UserProfileDto>(new Error("Auth.Unauthorized", "User is not authenticated."));

        var userId = currentUser.UserId;
        var user = await userManager.FindByIdAsync(userId.Value.ToString());

        if (user == null)
            return Result.Failure<UserProfileDto>(new Error("User.NotFound", "User profile not found."));

        // S6 #10 / T038: visiting profile as a pure service account must NOT create or query a Loyalty profile.
        var roles = await userManager.GetRolesAsync(user);
        if (Roles.IsPureServiceAccount(roles))
        {
            return Result.Success(new UserProfileDto(
                user.Id,
                user.Email!,
                user.FirstName ?? string.Empty,
                user.LastName ?? string.Empty,
                user.DateOfBirth,
                0,
                "NONE",
                0,
                0,
                0,
                false,
                "not_eligible",
                []
            ));
        }

        var loyaltyProfile = await loyaltyService.GetUserLoyaltyProfileAsync(userId.Value, ct);

        string goldReason = loyaltyProfile.GoldUpgradeStatusReason;
        if (context is not null &&
            !loyaltyProfile.GoldUpgradeAvailable &&
            Guid.TryParse(loyaltyProfile.GoldUpgradeOrderId, out var goldOrderId))
        {
            var order = await context.Orders.AsNoTracking()
                .SingleOrDefaultAsync(o => o.Id == new EntityId<Order>(goldOrderId) && o.UserId == userId.Value, ct);
            if (order is not null)
            {
                goldReason = order.Status switch
                {
                    OrderStatus.Paid => "used",
                    OrderStatus.PaymentProcessing => "payment_pending",
                    OrderStatus.PaymentOutcomeUnknown => "reconciliation_required",
                    _ when order.GoldPaymentOutcomeUnknown => "reconciliation_required",
                    _ => "reserved"
                };
            }
        }

        return Result.Success(new UserProfileDto(
            user.Id,
            user.Email!,
            user.FirstName ?? string.Empty,
            user.LastName ?? string.Empty,
            user.DateOfBirth,
            loyaltyProfile.Balance,
            loyaltyProfile.Tier,
            loyaltyProfile.LifetimePoints,
            loyaltyProfile.YearPoints,
            loyaltyProfile.YearVisits,
            loyaltyProfile.GoldUpgradeAvailable,
            goldReason,
            loyaltyProfile.PreviousMonthPendingGoldOrderIds ?? []
        ));
    }
}
