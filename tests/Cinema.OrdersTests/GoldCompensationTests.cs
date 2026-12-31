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
    private readonly string _adminId = Guid.NewGuid().ToString();
    [Theory]
    [InlineData(CheckoutPaymentState.None, "reserved")]
    [InlineData(CheckoutPaymentState.Dispatched, "payment_pending")]
    [InlineData(CheckoutPaymentState.Unknown, "reconciliation_required")]
    [InlineData(CheckoutPaymentState.TechnicalRefundPending, "reconciliation_required")]
    public async Task GetProfile_Reports_Authoritative_Gold_Reason_And_Separates_Previous_Month_Orders(
        CheckoutPaymentState paymentState, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        var activeGoldOrder = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        activeGoldOrder.StartPayment();
        var checkout = CheckoutAttempt.Start(activeGoldOrder, true, false);
        context.CheckoutAttempts.Add(checkout);
        context.Entry(checkout).Property(a => a.PaymentState).CurrentValue = paymentState;
        if (paymentState == CheckoutPaymentState.Unknown) activeGoldOrder.MarkPaymentOutcomeUnknown();
        context.Orders.Add(activeGoldOrder);
        await context.SaveChangesAsync(ct);

        var prior = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        prior.StartPayment();
        prior.MarkPaymentOutcomeUnknown();
        var settled = Order.New(EntityId<Order>.New(), 200m, userId, EntityId<Session>.New());
        settled.StartPayment();
        settled.MarkAsPaid("paid", "UAH", DateTime.UtcNow);
        context.Orders.AddRange(prior, settled);
        await context.SaveChangesAsync(ct);
        var oldMonthOrderId = prior.Id.Value.ToString();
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
            PreviousMonthPendingGoldOrderIds: [oldMonthOrderId, settled.Id.Value.ToString()],
            BirthdayGiftStatus: "issued", BirthdayRemaining: 88));

        var store = Substitute.For<IUserStore<User>>();
        var userManager = Substitute.For<UserManager<User>>(store, null!, null!, null!, null!, null!, null!, null!, null!);
        userManager.FindByIdAsync(userId.ToString()).Returns(new User { Id = userId, Email = "gold@cinema.test", FirstName = "Gold", LastName = "User" });

        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(2026, 3, 31, 23, 58, 0, TimeSpan.Zero));
        var handler = new GetProfileQueryHandler(currentUser, loyalty, userManager, context, clock);
        var profile = await handler.Handle(new GetProfileQuery(), ct);

        profile.IsSuccess.Should().BeTrue();
        profile.Value.LoyaltyBirthdayGiftStatus.Should().Be("issued");
        profile.Value.LoyaltyBirthdayRemaining.Should().Be(88);
        profile.Value.LoyaltyGoldNextMonthStartsAt!.Value.Offset.Should().Be(TimeSpan.FromHours(3));
        profile.Value.LoyaltyGoldNextMonthStartsAt.Value.Hour.Should().Be(3);
        profile.Value.LoyaltyGoldUpgradeAvailable.Should().BeFalse();
        profile.Value.LoyaltyGoldUpgradeStatusReason.Should().Be(reason);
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
        adminLoyalty.CompensateGoldLossAsync("comp-1", userId, goldOrder.Id.Value, _adminId, 170, "Lost Jan quota", ct)
            .Returns(new AdminGoldCompensationDto("comp-1", userId, goldOrder.Id.Value, 170, 370, "GOLD", true));

        var handler = new CompensateGoldLossCommandHandler(context, adminLoyalty);

        // Order with no GOLD evidence is rejected before calling Loyalty.
        Func<Task> withoutProof = () => handler.Handle(
            new CompensateGoldLossCommand("comp-0", userId, nonGoldOrder.Id.Value, _adminId, 170, "No proof"), ct);
        await withoutProof.Should().ThrowAsync<InvalidOperationException>();
        await adminLoyalty.DidNotReceiveWithAnyArgs().CompensateGoldLossAsync(default!, default, default, default!, default, default!, ct);

        var command = new CompensateGoldLossCommand("comp-1", userId, goldOrder.Id.Value, _adminId, 170, "Lost Jan quota");
        Func<Task> unproven = () => handler.Handle(command, ct);
        await unproven.Should().ThrowAsync<InvalidOperationException>();
        goldOrder.CompleteGoldCheckout();
        await context.SaveChangesAsync(ct);
        await unproven.Should().ThrowAsync<InvalidOperationException>();

        RecordTechnicalLoss(context, goldOrder);
        await context.SaveChangesAsync(ct);
        var result = await handler.Handle(
            new CompensateGoldLossCommand("comp-1", userId, goldOrder.Id.Value, _adminId, 170, "Lost Jan quota"), ct);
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
        adminLoyalty.CompensateGoldLossAsync("comp-dup", userId, goldOrder.Id.Value, _adminId, 170, "Lost GOLD", ct)
            .Returns<Task<AdminGoldCompensationDto>>(_ => throw new IdempotencyConflictException("duplicate compensationId"));

        var handler = new CompensateGoldLossCommandHandler(context, adminLoyalty);

        Func<Task> dupCall = () => handler.Handle(
            new CompensateGoldLossCommand("comp-dup", userId, goldOrder.Id.Value, _adminId, 170, "Lost GOLD"), ct);
        await dupCall.Should().ThrowAsync<IdempotencyConflictException>();

        Func<Task> badPoints = () => handler.Handle(
            new CompensateGoldLossCommand("comp-zero", userId, goldOrder.Id.Value, _adminId, 0, "Lost GOLD"), ct);
        await badPoints.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(170, 120, 50)]
    [InlineData(310, 230, 80)]
    [InlineData(360, 200, 160)]
    [InlineData(400, 230, 170)]
    public async Task Compensation_requires_the_exact_frozen_difference(int price, int standard, int points)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        var order = Order.New(EntityId<Order>.New(), price + 60, userId, EntityId<Session>.New());
        context.Orders.Add(order);
        RecordTechnicalLoss(context, order, price, standard);
        await context.SaveChangesAsync(ct);
        var admin = Substitute.For<IAdminLoyaltyService>();
        var handler = new CompensateGoldLossCommandHandler(context, admin);
        var command = new CompensateGoldLossCommand("loss", userId, order.Id.Value, _adminId, points, "Lost quota");
        Func<Task> wrong = () => handler.Handle(command with { Points = points + 1 }, ct);
        await wrong.Should().ThrowAsync<InvalidOperationException>();
        await handler.Handle(command, ct);
        await admin.Received(1).CompensateGoldLossAsync("loss", userId, order.Id.Value, _adminId, points, "Lost quota", ct);
    }

    private static void RecordTechnicalLoss(ApplicationDbContext context, Order goldOrder, int price = 400, int standard = 230)
    {
        var ticket = Ticket.Reserve(EntityId<Ticket>.New(), price + 60, goldOrder.Id, goldOrder.SessionId,
            EntityId<Seat>.New(), price < 350 ? "Premium" : "VIP");
        ticket.SetPricingBreakdown(price, 20, 40, standard + 60, 1);
        context.Tickets.Add(ticket);
        context.Entry(ticket).Property(t => t.TicketStatus).CurrentValue = TicketStatus.Released;
        context.Entry(goldOrder).Property(o => o.GoldTicketId).CurrentValue = ticket.Id.Value;
        context.Entry(goldOrder).Property(o => o.GoldOriginalTicketPrice).CurrentValue = price + 60;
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
