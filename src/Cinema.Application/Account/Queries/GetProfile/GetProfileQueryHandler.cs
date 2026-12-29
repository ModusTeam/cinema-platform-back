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
    IApplicationDbContext? context = null,
    TimeProvider? clock = null)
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
                var payment = await context.CheckoutAttempts.AsNoTracking()
                    .Where(a => a.OrderId == order.Id && a.ApplyGoldUpgrade)
                    .OrderByDescending(a => a.CreatedAt)
                    .Select(a => (CheckoutPaymentState?)a.PaymentState)
                    .FirstOrDefaultAsync(ct);
                goldReason = order.Status switch
                {
                    OrderStatus.Paid => "used",
                    OrderStatus.PaymentProcessing when payment == CheckoutPaymentState.None => "reserved",
                    OrderStatus.PaymentProcessing when payment == CheckoutPaymentState.Dispatched => "payment_pending",
                    OrderStatus.PaymentProcessing => "reconciliation_required",
                    OrderStatus.PaymentOutcomeUnknown => "reconciliation_required",
                    _ when order.GoldPaymentOutcomeUnknown => "reconciliation_required",
                    _ => "reserved"
                };
            }
        }

        var previous = loyaltyProfile.PreviousMonthPendingGoldOrderIds ?? [];
        if (context is not null && previous.Count > 0)
        {
            var ids = previous.Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty).Select(id => new EntityId<Order>(id)).ToArray();
            var unresolved = await context.Orders.AsNoTracking()
                .Where(o => ids.Contains(o.Id) && o.UserId == userId.Value &&
                    (o.Status == OrderStatus.PaymentProcessing || o.Status == OrderStatus.PaymentOutcomeUnknown ||
                     o.GoldPaymentOutcomeUnknown || o.GoldCheckoutState == GoldCheckoutState.CompensationPending))
                .Select(o => o.Id).ToListAsync(ct);
            previous = unresolved.Select(id => id.Value.ToString()).ToArray();
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var next = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        var description = goldReason switch
        {
            "available" => "Можна придбати один квиток Premium або VIP за ціною Standard.",
            "reserved" => "Перевагу GOLD зарезервовано для замовлення.",
            "payment_pending" => "Перевагу збережено до завершення оплати.",
            "reconciliation_required" => "Перевіряємо результат платежу. Не сплачуйте повторно.",
            "used" => "Цього місяця ви вже використали перевагу GOLD.",
            _ => "Для нової знижки потрібен рівень GOLD."
        };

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
            previous,
            TimeZoneInfo.ConvertTime(next, TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv")),
            description,
            loyaltyProfile.BirthdayGiftStatus,
            loyaltyProfile.BirthdayRemaining,
            loyaltyProfile.BirthdayGiftStatus switch
            {
                "available" => "Бали ×2 у межах бюджету. Подарунок 25 балів за грошову оплату від 150 грн.",
                "reserved" => "Подарунок зарезервовано до завершення обробки замовлення.",
                "issued" when loyaltyProfile.BirthdayRemaining == 0 => "Подарунок 25 балів отримано. Бюджет 100/100 використано.",
                "issued" => $"Подарунок 25 балів отримано. Залишок бюджету {loyaltyProfile.BirthdayRemaining}/100.",
                "missing_date" => "Вкажіть дату народження щонайменше за 30 календарних днів до дня народження.",
                _ => null
            }
        ));
    }
}
