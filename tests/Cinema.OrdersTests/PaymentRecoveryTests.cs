using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Payments;
using Cinema.Application.Common.Settings;
using Cinema.Application.Common.Utils;
using Cinema.Application.Orders.IntegrationEvents;
using Cinema.Application.Orders.Queries.GetOrderStatus;
using Cinema.Application.Orders.Services;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class PaymentRecoveryTests
{
    [Fact]
    public async Task SuccessThenCrash_Recovers_Single_Paid_Order_Within_Window_And_Replays_After_EndTime()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        // Provider committed payment, but local checkout crashed with Unknown outcome before Paid.
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.Payment.ProcessPaymentAsync(100m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns<Task<PaymentResult>>(_ => throw new TimeoutException("lost payment response"));

        var initial = await fixture.CheckoutAsync();
        initial.Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        attempt.PaymentKey.Should().NotBeNullOrWhiteSpace();
        attempt.PaymentState.Should().Be(CheckoutPaymentState.Unknown);

        // Record matching provider evidence in persistent MockPaymentProvider (survives restart).
        var providerPaid = await fixture.MockProvider.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attempt.Id, attempt.PaymentKey!, 100m, "UAH", "tok_ok"), ct);
        providerPaid.Status.Should().Be(PaymentProviderStatus.Succeeded);

        // Restart recovery within D6 grace window (Start + 5m) finalizes Paid + Valid + 1 event.
        fixture.Clock.SetUtcNow(start.AddMinutes(5));
        await fixture.RecoverPendingPaymentsAsync();

        fixture.Context.ChangeTracker.Clear();
        var paidOrder = await fixture.Context.Orders.SingleAsync(ct);
        paidOrder.Status.Should().Be(OrderStatus.Paid);
        paidOrder.PaymentTransactionId.Should().Be(providerPaid.ProviderPaymentId);
        paidOrder.PaidAt.Should().NotBeNull();
        (await fixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Valid);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).ClosedAt.Should().NotBeNull();
        await fixture.Publisher.Received(1).Publish(Arg.Any<TicketPurchasedEvent>(), Arg.Any<CancellationToken>());

        // Replay after EndTime returns original Paid without re-checking D6 window or publishing again.
        fixture.Clock.SetUtcNow(end.AddHours(1));
        var replay = await fixture.CheckoutAsync();
        replay.IsSuccess.Should().BeTrue();
        await fixture.Publisher.Received(1).Publish(Arg.Any<TicketPurchasedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SuccessThenCrash_After_EndTime_Blocks_Issuance_And_Triggers_T028_Technical_Refund()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        var refundPointsKey = DeterministicGuid.Create($"refund-{fixture.Order.Id.Value}").ToString();
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.Gold.CalculateAsync(Arg.Any<Session>(), Arg.Any<IReadOnlyCollection<GoldUpgradeTicketPrice>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoldUpgradePricingQuote(true, 80m, 20m, fixture.Seat.Id.Value, 100m, 80m, null)));
        fixture.Loyalty.UseGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 80m, Arg.Any<CancellationToken>())
            .Returns((true, 30, 50m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((true, 70, ""));
        fixture.Payment.ProcessPaymentAsync(50m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns<Task<PaymentResult>>(_ => throw new TimeoutException("lost payment response"));

        (await fixture.CheckoutAsync(gold: true, usePoints: true)).Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        var providerPaid = await fixture.MockProvider.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attempt.Id, attempt.PaymentKey!, 50m, "UAH", "tok_ok"), ct);
        providerPaid.Status.Should().Be(PaymentProviderStatus.Succeeded);

        // First confirmation arrives AFTER EndTime -> issuance blocked, technical refund staged, 0 Valid tickets!
        fixture.Clock.SetUtcNow(end.AddMinutes(1));
        await fixture.RecoverPendingPaymentsAsync();

        fixture.Context.ChangeTracker.Clear();
        var blockedAttempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        blockedAttempt.IssuanceBlocked.Should().BeTrue();
        blockedAttempt.PaymentState.Should().Be(CheckoutPaymentState.TechnicalRefundPending);
        blockedAttempt.TechnicalRefundKey.Should().NotBeNullOrWhiteSpace();
        (await fixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Reserved);
        await fixture.Publisher.DidNotReceiveWithAnyArgs().Publish(Arg.Any<TicketPurchasedEvent>(), ct);

        // Script lost refund ACK: GOLD and points MUST remain held until refund is confirmed!
        await fixture.MockProvider.ConfigureBehaviorAsync(blockedAttempt.TechnicalRefundKey!, MockPaymentBehavior.RefundTimeoutAfterSuccess, ct);
        await fixture.RecoverTechnicalRefundsAsync();

        await fixture.Loyalty.DidNotReceiveWithAnyArgs().RefundPointsAsync(default, default, default, default!, ct);
        await fixture.Loyalty.DidNotReceiveWithAnyArgs().RollbackGoldUpgradeAsync(default, default, ct);

        // Next recovery cycle uses lookup -> sees confirmed refund, then restores points & GOLD, 0 rewards!
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, refundPointsKey, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        fixture.Loyalty.RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>())
            .Returns((true, ""));

        await fixture.RecoverTechnicalRefundsAsync();

        fixture.Context.ChangeTracker.Clear();
        var finalOrder = await fixture.Context.Orders.SingleAsync(ct);
        finalOrder.Status.Should().Be(OrderStatus.Failed);
        finalOrder.GoldCheckoutState.Should().Be(GoldCheckoutState.Compensated);
        (await fixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Released);
        var finalAttempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        finalAttempt.PaymentState.Should().Be(CheckoutPaymentState.TechnicalRefunded);
        finalAttempt.ProviderRefundId.Should().NotBeNullOrWhiteSpace();
        finalAttempt.DebitState.Should().Be(CheckoutDebitState.Refunded);
        finalAttempt.ClosedAt.Should().NotBeNull();
        await fixture.Loyalty.Received(1).RefundPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, refundPointsKey, Arg.Any<CancellationToken>());
        await fixture.Loyalty.Received(1).RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>());
        await fixture.Publisher.DidNotReceiveWithAnyArgs().Publish(Arg.Any<TicketPurchasedEvent>(), ct);

        var statusDto = await new GetOrderStatusQueryHandler(fixture.Context, fixture.CurrentUser)
            .Handle(new GetOrderStatusQuery(fixture.Order.Id.Value), ct);
        statusDto.Value.PaymentState.Should().Be(nameof(CheckoutPaymentState.TechnicalRefunded));
    }

    [Fact]
    public async Task PaymentRecovery_Declined_Compensates_Points_And_Gold()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        var refundPointsKey = DeterministicGuid.Create($"refund-{fixture.Order.Id.Value}").ToString();
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.Gold.CalculateAsync(Arg.Any<Session>(), Arg.Any<IReadOnlyCollection<GoldUpgradeTicketPrice>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoldUpgradePricingQuote(true, 80m, 20m, fixture.Seat.Id.Value, 100m, 80m, null)));
        fixture.Loyalty.UseGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 80m, Arg.Any<CancellationToken>())
            .Returns((true, 30, 50m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((true, 70, ""));
        fixture.Payment.ProcessPaymentAsync(50m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns<Task<PaymentResult>>(_ => throw new TimeoutException("lost decline response"));

        (await fixture.CheckoutAsync(gold: true, usePoints: true)).Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        var declined = await fixture.MockProvider.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attempt.Id, attempt.PaymentKey!, 50m, "UAH", "test_fail_token"), ct);
        declined.Status.Should().Be(PaymentProviderStatus.Declined);

        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, refundPointsKey, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        fixture.Loyalty.RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>())
            .Returns((true, ""));

        await fixture.RecoverPendingPaymentsAsync();

        fixture.Context.ChangeTracker.Clear();
        (await fixture.Context.Orders.SingleAsync(ct)).Status.Should().Be(OrderStatus.Failed);
        (await fixture.Context.Orders.SingleAsync(ct)).GoldCheckoutState.Should().Be(GoldCheckoutState.Compensated);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).DebitState.Should().Be(CheckoutDebitState.Refunded);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).ClosedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task TechnicalRefund_ZeroCash_Skips_Provider_And_Restores_Bonuses()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.Payment.ProcessPaymentAsync(0m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fixture.Clock.SetUtcNow(end.AddMinutes(5));
                return PaymentResult.Success("zero-cash-ref");
            });

        // Order total 100, 100 points -> 0 cash.
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 100m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 0m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 100, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, 0, ""));
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 100, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, ""));

        (await fixture.CheckoutAsync(usePoints: true)).Error.Code.Should().Be("Order.LatePaymentOutsideGrace");

        // Zero monetary part succeeds without calling provider adapter at all.
        await fixture.RecoverTechnicalRefundsAsync();

        fixture.Context.ChangeTracker.Clear();
        var attempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        attempt.PaymentState.Should().Be(CheckoutPaymentState.TechnicalRefunded);
        attempt.ProviderRefundId.Should().BeNull();
        attempt.DebitState.Should().Be(CheckoutDebitState.Refunded);
        attempt.ClosedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task TechnicalRefund_Refuses_When_Valid_Ticket_Exists_And_Marks_ReconciliationRequired()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        // Simulate late payment staged for technical refund, then conflicting Valid ticket appears.
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.Payment.ProcessPaymentAsync(100m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fixture.Clock.SetUtcNow(end.AddMinutes(5));
                return PaymentResult.Success("late-conflict-tx");
            });

        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Order.LatePaymentOutsideGrace");

        var attemptBefore = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        var ticket = await fixture.Context.Tickets.SingleAsync(ct);
        fixture.Context.Entry(ticket).Property(t => t.TicketStatus).CurrentValue = TicketStatus.Valid;
        await fixture.Context.SaveChangesAsync(ct);

        await fixture.RecoverTechnicalRefundsAsync();

        fixture.Context.ChangeTracker.Clear();
        var attemptAfter = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        attemptAfter.PaymentState.Should().Be(CheckoutPaymentState.ReconciliationRequired);
        attemptAfter.ProviderRefundId.Should().BeNull();
        // Verify zero refunds created in MockPaymentProvider.
        var refundLookup = await fixture.MockProvider.GetRefundStatusAsync(
            new GetRefundStatusRequest(attemptAfter.Id, attemptBefore.TechnicalRefundKey!, null, "late-conflict-tx", 100m, "UAH"), ct);
        refundLookup.Status.Should().Be(PaymentProviderStatus.Unknown);
    }

    private sealed class MutableClock(DateTime initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    private sealed class RecoveryFixture : IAsyncDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"cinema-recovery-{Guid.NewGuid():N}");
        public ApplicationDbContext Context { get; }
        public Guid UserId { get; } = Guid.NewGuid();
        public Session Session { get; private set; } = null!;
        public Seat Seat { get; private set; } = null!;
        public Order Order { get; private set; } = null!;
        public MutableClock Clock { get; }
        public CheckoutPolicyOptions Policy { get; } = new() { LatePaymentGraceMinutes = 10 };
        public MockPaymentProvider MockProvider { get; }
        public IPaymentService Payment { get; } = Substitute.For<IPaymentService>();
        public ILoyaltyService Loyalty { get; } = Substitute.For<ILoyaltyService>();
        public ISeatLockingService Locks { get; } = Substitute.For<ISeatLockingService>();
        public IGoldUpgradePricingService Gold { get; } = Substitute.For<IGoldUpgradePricingService>();
        public IPublishEndpoint Publisher { get; } = Substitute.For<IPublishEndpoint>();
        public ICurrentUserService CurrentUser { get; } = Substitute.For<ICurrentUserService>();

        private RecoveryFixture(DateTime start)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            Context = new RecoveryDbContext(options);
            Clock = new MutableClock(start.AddMinutes(-5));
            MockProvider = new MockPaymentProvider(
                Options.Create(new PaymentProviderOptions
                {
                    Provider = "Mock",
                    MockStatePath = Path.Combine(_tempDir, "state.json"),
                    WebhookSecret = "recovery-secret"
                }),
                NullLogger<MockPaymentProvider>.Instance);
            CurrentUser.UserId.Returns(UserId);
        }

        public static async Task<RecoveryFixture> CreateAsync(DateTime start, DateTime end)
        {
            var fixture = new RecoveryFixture(start);
            var hall = Hall.Create(EntityId<Hall>.New(), "Recovery hall");
            var seatType = SeatType.New(EntityId<SeatType>.New(), "Premium", null);
            fixture.Seat = Seat.New(EntityId<Seat>.New(), "A", 1, 1, 1, SeatStatus.Active, hall.Id, seatType.Id);
            hall.ApplyLayout([fixture.Seat]);
            var pricing = Pricing.New(EntityId<Pricing>.New(), "Recovery pricing");
            fixture.Session = Session.Create(EntityId<Session>.New(), start, end,
                EntityId<Movie>.New(), hall.Id, pricing.Id, true);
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

        private OrderCheckoutOrchestrator CreateOrchestrator() => new(
            Context, Loyalty, Payment, Locks, Gold, Publisher,
            NullLogger<OrderCheckoutOrchestrator>.Instance, Clock, Policy, MockProvider);

        public Task<Result<Guid>> CheckoutAsync(bool gold = false, bool usePoints = false)
            => CreateOrchestrator().ProcessCheckoutAsync(UserId, Order.Id.Value, gold, usePoints, "token", TestContext.Current.CancellationToken);

        public Task RecoverPendingPaymentsAsync()
            => CreateOrchestrator().RecoverPendingPaymentsAsync(TestContext.Current.CancellationToken);

        public Task RecoverTechnicalRefundsAsync()
            => CreateOrchestrator().RecoverTechnicalRefundsAsync(TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class RecoveryDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
