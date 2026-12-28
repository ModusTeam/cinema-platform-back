using Cinema.Application.Account.Queries.GetProfile;
using Cinema.Application.AdminLoyalty.Commands;
using Cinema.Application.Common.Exceptions;
using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class GoldCompensationTests
{
    [Fact]
    public async Task GetProfile_Reports_Authoritative_Gold_Reason_And_Separates_Previous_Month_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        var activeGoldOrder = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        activeGoldOrder.StartPayment();
        activeGoldOrder.MarkPaymentOutcomeUnknown();
        context.Orders.Add(activeGoldOrder);
        await context.SaveChangesAsync(ct);

        var oldMonthOrderId = Guid.NewGuid().ToString();
        var currentUser = Substitute.For<ICurrentUserService>();
        currentUser.UserId.Returns(userId);
        var loyalty = Substitute.For<ILoyaltyService>();
        loyalty.GetUserLoyaltyProfileAsync(userId, ct).Returns(new LoyaltyProfileDto(
            Balance: 300,
            LifetimePoints: 5000,
            YearPoints: 5000,
            YearVisits: 20,
            Tier: "GOLD",
            TierExpiresAt: null,
            BalanceExpiresAt: null,
            IsBirthdayWeek: false,
            GoldUpgradeAvailable: false,
            GoldUpgradeStatusReason: "reserved",
            GoldUpgradeOrderId: activeGoldOrder.Id.Value.ToString(),
            PreviousMonthPendingGoldOrderIds: [oldMonthOrderId]));

        var store = Substitute.For<IUserStore<User>>();
        var userManager = Substitute.For<UserManager<User>>(store, null!, null!, null!, null!, null!, null!, null!, null!);
        userManager.FindByIdAsync(userId.ToString()).Returns(new User { Id = userId, Email = "gold@cinema.test", FirstName = "Gold", LastName = "User" });

        var handler = new GetProfileQueryHandler(currentUser, loyalty, userManager, context);
        var profile = await handler.Handle(new GetProfileQuery(), ct);

        profile.IsSuccess.Should().BeTrue();
        profile.Value.LoyaltyGoldUpgradeAvailable.Should().BeFalse();
        profile.Value.LoyaltyGoldUpgradeStatusReason.Should().Be("reconciliation_required");
        profile.Value.LoyaltyPreviousMonthPendingGoldOrderIds.Should().ContainSingle().Which.Should().Be(oldMonthOrderId);
    }

    [Fact]
    public async Task CompensateGoldLoss_Rejects_Order_Without_Gold_Evidence_And_Allows_Verified_Loss()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        var nonGoldOrder = Order.New(EntityId<Order>.New(), 100m, userId, EntityId<Session>.New());
        var goldOrder = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        context.Orders.AddRange(nonGoldOrder, goldOrder);
        context.Entry(goldOrder).Property(o => o.GoldCheckoutState).CurrentValue = GoldCheckoutState.Consumed;
        await context.SaveChangesAsync(ct);

        var adminLoyalty = Substitute.For<IAdminLoyaltyService>();
        adminLoyalty.CompensateGoldLossAsync("comp-1", userId, goldOrder.Id.Value, "admin-1", 170, "Lost Jan quota", ct)
            .Returns(new AdminGoldCompensationDto("comp-1", userId, goldOrder.Id.Value, 170, 370, "GOLD", true));

        var handler = new CompensateGoldLossCommandHandler(context, adminLoyalty);

        // Order with no GOLD evidence is rejected before calling Loyalty.
        Func<Task> withoutProof = () => handler.Handle(
            new CompensateGoldLossCommand("comp-0", userId, nonGoldOrder.Id.Value, "admin-1", 170, "No proof"), ct);
        await withoutProof.Should().ThrowAsync<InvalidOperationException>();
        await adminLoyalty.DidNotReceiveWithAnyArgs().CompensateGoldLossAsync(default!, default, default, default!, default, default!, ct);

        var command = new CompensateGoldLossCommand("comp-1", userId, goldOrder.Id.Value, "admin-1", 170, "Lost Jan quota");
        Func<Task> unproven = () => handler.Handle(command, ct);
        await unproven.Should().ThrowAsync<InvalidOperationException>();
        goldOrder.CompleteGoldCheckout();
        await context.SaveChangesAsync(ct);
        await unproven.Should().ThrowAsync<InvalidOperationException>();

        RecordTechnicalLoss(context, goldOrder);
        await context.SaveChangesAsync(ct);
        var result = await handler.Handle(
            new CompensateGoldLossCommand("comp-1", userId, goldOrder.Id.Value, "admin-1", 170, "Lost Jan quota"), ct);
        result.Balance.Should().Be(370);
        result.Points.Should().Be(170);
    }

    [Fact]
    public async Task CompensateGoldLoss_Propagates_Conflict_And_Rejects_Missing_Parameters()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        var goldOrder = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        context.Orders.Add(goldOrder);
        RecordTechnicalLoss(context, goldOrder);
        await context.SaveChangesAsync(ct);

        var adminLoyalty = Substitute.For<IAdminLoyaltyService>();
        adminLoyalty.CompensateGoldLossAsync("comp-dup", userId, goldOrder.Id.Value, "admin-99", 150, "Lost GOLD", ct)
            .Returns<Task<AdminGoldCompensationDto>>(_ => throw new IdempotencyConflictException("duplicate compensationId"));

        var handler = new CompensateGoldLossCommandHandler(context, adminLoyalty);

        Func<Task> dupCall = () => handler.Handle(
            new CompensateGoldLossCommand("comp-dup", userId, goldOrder.Id.Value, "admin-99", 150, "Lost GOLD"), ct);
        await dupCall.Should().ThrowAsync<IdempotencyConflictException>();

        Func<Task> badPoints = () => handler.Handle(
            new CompensateGoldLossCommand("comp-zero", userId, goldOrder.Id.Value, "admin-99", 0, "Lost GOLD"), ct);
        await badPoints.Should().ThrowAsync<ArgumentException>();
    }

    private static void RecordTechnicalLoss(ApplicationDbContext context, Order goldOrder)
    {
        var attempt = CheckoutAttempt.Start(goldOrder, true, false);
        attempt.MarkIssuanceBlocked(goldOrder, "Order.LatePaymentOutsideGrace");
        attempt.ConfirmTechnicalRefunded(goldOrder, "refund");
        context.CheckoutAttempts.Add(attempt);
        context.Entry(goldOrder).Property(o => o.GoldCheckoutState).CurrentValue = GoldCheckoutState.Compensated;
        context.Entry(goldOrder).Property(o => o.GoldUseConfirmed).CurrentValue = true;
        context.Entry(goldOrder).Property(o => o.Status).CurrentValue = OrderStatus.Failed;
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        return new GoldCompTestDbContext(options);
    }

    private sealed class GoldCompTestDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
