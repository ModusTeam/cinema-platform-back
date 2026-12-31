using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Payments;
using Cinema.Application.Common.Settings;
using Cinema.Application.Orders.IntegrationEvents;
using Cinema.Application.Orders.Services;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Persistence;
using Cinema.Orders.Domain.Policies;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class SessionBoundaryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(30)]
    public void Policy_Accepts_Valid_Grace_Range(int minutes)
    {
        var options = new CheckoutPolicyOptions { LatePaymentGraceMinutes = minutes };
        options.ValidatedGraceMinutes().Should().Be(minutes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public void Policy_Rejects_Out_Of_Range_Grace(int minutes)
    {
        var options = new CheckoutPolicyOptions { LatePaymentGraceMinutes = minutes };
        Action validate = () => options.ValidatedGraceMinutes();
        validate.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Policy_Rejects_Missing_Grace_Configuration()
    {
        var options = new CheckoutPolicyOptions { LatePaymentGraceMinutes = null };
        Action validate = () => options.ValidatedGraceMinutes();
        validate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task SessionBoundary_Start_Allowed_Before_StartTime_And_Rejected_At_Exact_Boundary()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        await using var fixture = await BoundaryFixture.CreateAsync(start, end, graceMinutes: 10);
        fixture.Clock.SetUtcNow(start); // Exact StartTime boundary.

        var atBoundary = await fixture.CheckoutAsync();
        atBoundary.Error.Code.Should().Be("Session.Started");
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, TestContext.Current.CancellationToken);

        // 1 second before StartTime is allowed.
        fixture.Clock.SetUtcNow(start.AddSeconds(-1));
        fixture.Payment.ProcessPaymentAsync(100m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Success("tx-before-start"));
        (await fixture.CheckoutAsync()).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task SessionBoundary_Inclusive_Grace_Allows_191000_And_Blocks_191001_Preserving_Gold_And_Points()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;

        // Timely start at Start - 10s, payment confirms at exact Start + 10m00s -> allowed!
        await using (var okFixture = await BoundaryFixture.CreateAsync(start, end, graceMinutes: 10))
        {
            okFixture.Clock.SetUtcNow(start.AddSeconds(-10));
            okFixture.Payment.ProcessPaymentAsync(100m, "UAH", "token", Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    okFixture.Clock.SetUtcNow(start.AddMinutes(10));
                    return PaymentResult.Success("tx-at-grace-edge");
                });

            var res = await okFixture.CheckoutAsync();
            res.IsSuccess.Should().BeTrue();
            (await okFixture.Context.Orders.SingleAsync(ct)).Status.Should().Be(OrderStatus.Paid);
            (await okFixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Valid);

            // Replay of already Paid order AFTER EndTime returns original success without re-checking window.
            okFixture.Clock.SetUtcNow(end.AddHours(1));
            var replay = await okFixture.CheckoutAsync();
            replay.IsSuccess.Should().BeTrue();
        }

        // Timely start at Start - 10s, payment confirms at Start + 10m01s -> issuance blocked for T028!
        await using (var lateFixture = await BoundaryFixture.CreateAsync(start, end, graceMinutes: 10))
        {
            lateFixture.Clock.SetUtcNow(start.AddSeconds(-10));
            lateFixture.Gold.CalculateAsync(Arg.Any<Session>(), Arg.Any<IReadOnlyCollection<GoldUpgradeTicketPrice>>(), Arg.Any<CancellationToken>())
                .Returns(Result.Success(new GoldUpgradePricingQuote(true, 80m, 20m, lateFixture.Seat.Id.Value, 100m, 80m, null)));
            lateFixture.Loyalty.UseGoldUpgradeAsync(lateFixture.UserId, lateFixture.Order.Id.Value, Arg.Any<CancellationToken>())
                .Returns((true, ""));
            lateFixture.Payment.ProcessPaymentAsync(80m, "UAH", "token", Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    lateFixture.Clock.SetUtcNow(start.AddMinutes(10).AddSeconds(1));
                    return PaymentResult.Success("tx-past-grace");
                });

            var res = await lateFixture.CheckoutAsync(gold: true);
            res.Error.Code.Should().Be("Order.LatePaymentOutsideGrace");

            lateFixture.Context.ChangeTracker.Clear();
            var order = await lateFixture.Context.Orders.SingleAsync(ct);
            order.Status.Should().Be(OrderStatus.PaymentOutcomeUnknown);
            order.GoldCheckoutState.Should().Be(GoldCheckoutState.Consumed);
            (await lateFixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Reserved);
            (await lateFixture.Context.CheckoutAttempts.SingleAsync(ct)).IssuanceBlocked.Should().BeTrue();
            await lateFixture.Publisher.DidNotReceiveWithAnyArgs().Publish(Arg.Any<TicketPurchasedEvent>(), ct);
            await lateFixture.Loyalty.DidNotReceiveWithAnyArgs().RollbackGoldUpgradeAsync(default, default, ct);
        }
    }

    [Fact]
    public async Task SessionBoundary_Zero_Grace_Blocks_Exact_StartTime_And_Config_Change_Preserves_Frozen_Grace()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        await using var zeroFixture = await BoundaryFixture.CreateAsync(start, end, graceMinutes: 0);
        zeroFixture.Clock.SetUtcNow(start.AddSeconds(-5));
        zeroFixture.Payment.ProcessPaymentAsync(100m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                zeroFixture.Clock.SetUtcNow(start); // Exact StartTime forbidden when grace == 0.
                return PaymentResult.Success("tx-at-start");
            });

        var res = await zeroFixture.CheckoutAsync();
        res.Error.Code.Should().Be("Order.LatePaymentOutsideGrace");

        // Config change 10 -> 0 after attempt creation preserves the attempt's frozen GraceMinutes == 10.
        var session = zeroFixture.Session;
        CheckoutGracePolicy.CanIssueTickets(session, frozenGraceMinutes: 10, start.AddSeconds(-5), start.AddMinutes(5))
            .Should().BeTrue();
        CheckoutGracePolicy.CanIssueTickets(session, frozenGraceMinutes: 0, start.AddSeconds(-5), start)
            .Should().BeFalse();
    }

    [Fact]
    public void SessionBoundary_EndTime_And_Cancellation_Always_Block_Even_Within_Occupancy_Or_Grace()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var shortEnd = start.AddMinutes(5);
        var occupancyEnd = start.AddMinutes(20);
        var session = Session.Create(EntityId<Session>.New(), start, shortEnd,
            EntityId<Movie>.New(), EntityId<Hall>.New(), EntityId<Pricing>.New(),
            occupancyEndTime: occupancyEnd);

        // Even with 10-minute grace and 20-minute OccupancyEndTime, screening EndTime (5m) is strict.
        CheckoutGracePolicy.CanIssueTickets(session, 10, start.AddMinutes(-1), shortEnd.AddSeconds(-1)).Should().BeTrue();
        CheckoutGracePolicy.CanIssueTickets(session, 10, start.AddMinutes(-1), shortEnd).Should().BeFalse();
        CheckoutGracePolicy.CanIssueTickets(session, 10, start.AddMinutes(-1), shortEnd.AddMinutes(2)).Should().BeFalse();

        // Cancelled session blocks issuance even before StartTime.
        session.Cancel(start.AddMinutes(-10));
        CheckoutGracePolicy.CanStartPayment(session, start.AddMinutes(-5)).Should().BeFalse();
        CheckoutGracePolicy.CanIssueTickets(session, 10, start.AddMinutes(-15), start.AddMinutes(-5)).Should().BeFalse();
    }

    private sealed class MutableClock(DateTime initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    private sealed class BoundaryFixture : IAsyncDisposable
    {
        public ApplicationDbContext Context { get; }
        public Guid UserId { get; } = Guid.NewGuid();
        public Session Session { get; private set; } = null!;
        public Seat Seat { get; private set; } = null!;
        public Order Order { get; private set; } = null!;
        public MutableClock Clock { get; }
        public CheckoutPolicyOptions Policy { get; }
        public IPaymentService Payment { get; } = Substitute.For<IPaymentService>();
        public ILoyaltyService Loyalty { get; } = Substitute.For<ILoyaltyService>();
        public ISeatLockingService Locks { get; } = Substitute.For<ISeatLockingService>();
        public IGoldUpgradePricingService Gold { get; } = Substitute.For<IGoldUpgradePricingService>();
        public IPublishEndpoint Publisher { get; } = Substitute.For<IPublishEndpoint>();

        private BoundaryFixture(DateTime start, int graceMinutes)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            Context = new BoundaryDbContext(options);
            Clock = new MutableClock(start.AddMinutes(-5));
            Policy = new CheckoutPolicyOptions { LatePaymentGraceMinutes = graceMinutes };
        }

        public static async Task<BoundaryFixture> CreateAsync(DateTime start, DateTime end, int graceMinutes)
        {
            var fixture = new BoundaryFixture(start, graceMinutes);
            var hall = Hall.Create(EntityId<Hall>.New(), "Boundary hall");
            var seatType = SeatType.New(EntityId<SeatType>.New(), "Premium", null);
            fixture.Seat = Seat.New(EntityId<Seat>.New(), "A", 1, 1, 1, SeatStatus.Active, hall.Id, seatType.Id);
            hall.ApplyLayout([fixture.Seat]);
            var pricing = Pricing.New(EntityId<Pricing>.New(), "Boundary pricing");
            fixture.Session = Session.Create(EntityId<Session>.New(), start, end,
                EntityId<Movie>.New(), hall.Id, pricing.Id, true, occupancyEndTime: end.AddMinutes(15));
            fixture.Order = OrderTicketFixture.CreateAndTrack(
                fixture.Context, fixture.UserId, fixture.Session, [fixture.Seat],
                new Dictionary<EntityId<Seat>, decimal> { [fixture.Seat.Id] = 100m },
                TicketStatus.Reserved);
            fixture.Context.Halls.Add(hall);
            fixture.Context.SeatTypes.Add(seatType);
            fixture.Context.Pricings.Add(pricing);
            fixture.Context.Sessions.Add(fixture.Session);
            await fixture.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
            return fixture;
        }

        public Task<Result<Guid>> CheckoutAsync(bool gold = false, bool usePoints = false)
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance, Clock, Policy);
            return orchestrator.ProcessCheckoutAsync(
                UserId, Order.Id.Value, gold, usePoints, "token", TestContext.Current.CancellationToken);
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private sealed class BoundaryDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
