using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Payments;
using Cinema.Application.Common.Utils;
using Cinema.Application.Orders.Queries.GetOrderStatus;
using Cinema.Application.Orders.Services;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Persistence;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class DebitReconciliationTests
{
    [Theory]
    [InlineData("timeout")]
    [InlineData("transport")]
    [InlineData("internal")]
    public async Task DeductResponseLost_Defers_Payment_Retains_Intent_And_Completes_On_Applied_Resolution(string failureMode)
    {
        await using var fixture = await DebitFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var expectedDeductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));

        bool intentPersistedBeforeRpc = false;
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, expectedDeductKey, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
                intentPersistedBeforeRpc = attempt.DebitPoints == 80
                    && attempt.DebitKey == expectedDeductKey
                    && attempt.DebitState == CheckoutDebitState.Pending;
                return failureMode switch
                {
                    "timeout" => throw new TimeoutException("lost debit response"),
                    "transport" => (false, 0, "Loyalty service error: DeadlineExceeded"),
                    _ => (false, 0, "Internal server error processing loyalty points")
                };
            });

        var first = await fixture.CheckoutAsync(usePoints: true, idempotencyKey: "debit-k1");
        first.Error.Code.Should().Be("Loyalty.DebitOutcomeUnknown");
        intentPersistedBeforeRpc.Should().BeTrue();
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, ct);

        fixture.Context.ChangeTracker.Clear();
        var order = await fixture.Context.Orders.SingleAsync(ct);
        order.Status.Should().Be(OrderStatus.PaymentOutcomeUnknown);
        (await fixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Reserved);
        var persistedAttempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        persistedAttempt.DebitState.Should().Be(CheckoutDebitState.Unknown);
        persistedAttempt.ClosedAt.Should().BeNull();

        var statusQuery = new GetOrderStatusQueryHandler(fixture.Context, fixture.CurrentUser);
        var status = await statusQuery.Handle(new GetOrderStatusQuery(fixture.Order.Id.Value), ct);
        status.Value.Status.Should().Be(nameof(OrderStatus.PaymentOutcomeUnknown));
        status.Value.DebitState.Should().Be(nameof(CheckoutDebitState.Unknown));

        // While Loyalty reports Unresolved, still no charge and no FailOrder.
        fixture.Loyalty.ResolveCheckoutDebitAsync(fixture.UserId, fixture.Order.Id.Value, 80, expectedDeductKey, false, Arg.Any<CancellationToken>())
            .Returns(new CheckoutDebitResolutionResult(CheckoutDebitResolutionStatus.Unresolved, 0, "still pending"));
        var unresolvedRetry = await fixture.CheckoutAsync(usePoints: true, idempotencyKey: "debit-k1");
        unresolvedRetry.Error.Code.Should().Be("Loyalty.DebitOutcomeUnknown");
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, ct);

        // Once Loyalty confirms Applied, retry completes payment ONCE without a second debit.
        fixture.Loyalty.ResolveCheckoutDebitAsync(fixture.UserId, fixture.Order.Id.Value, 80, expectedDeductKey, false, Arg.Any<CancellationToken>())
            .Returns(new CheckoutDebitResolutionResult(CheckoutDebitResolutionStatus.Applied, 420, ""));
        fixture.Payment.ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Success("tx-recovered"));

        var resumed = await fixture.CheckoutAsync(usePoints: true, idempotencyKey: "debit-k1");
        resumed.IsSuccess.Should().BeTrue();
        await fixture.Loyalty.Received(1).DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, expectedDeductKey, Arg.Any<CancellationToken>());
        await fixture.Payment.Received(1).ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>());
        fixture.Context.ChangeTracker.Clear();
        (await fixture.Context.Orders.SingleAsync(ct)).Status.Should().Be(OrderStatus.Paid);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).DebitState.Should().Be(CheckoutDebitState.Applied);
    }

    [Fact]
    public async Task Cancelled_Uncertain_Debit_Closes_Without_New_Debit_Or_Charge()
    {
        await using var fixture = await DebitFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((false, 0, "Loyalty service error: Unavailable"));

        (await fixture.CheckoutAsync(usePoints: true, idempotencyKey: "cancel-k1")).Error.Code
            .Should().Be("Loyalty.DebitOutcomeUnknown");

        fixture.Loyalty.ResolveCheckoutDebitAsync(fixture.UserId, fixture.Order.Id.Value, 80, deductKey, true, Arg.Any<CancellationToken>())
            .Returns(new CheckoutDebitResolutionResult(CheckoutDebitResolutionStatus.ClosedWithoutDebit, 0, ""));

        var cancelled = await fixture.CancelUncertainDebitAsync();
        cancelled.IsSuccess.Should().BeTrue();

        fixture.Context.ChangeTracker.Clear();
        (await fixture.Context.Orders.SingleAsync(ct)).Status.Should().Be(OrderStatus.Failed);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).DebitState.Should().Be(CheckoutDebitState.ClosedWithoutDebit);

        // Retry after closure cannot create a new debit or charge.
        var retry = await fixture.CheckoutAsync(usePoints: true, idempotencyKey: "cancel-k2");
        retry.Error.Code.Should().Be("Order.InvalidState");
        await fixture.Loyalty.Received(1).DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>());
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, ct);
    }

    [Fact]
    public async Task Refunded_Debit_Cannot_Be_Charged_On_Retry()
    {
        await using var fixture = await DebitFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        var refundKey = DeterministicGuid.Create($"refund-{fixture.Order.Id.Value}").ToString();
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((false, 0, "Loyalty service error: Unavailable"));

        (await fixture.CheckoutAsync(usePoints: true)).Error.Code.Should().Be("Loyalty.DebitOutcomeUnknown");

        fixture.Loyalty.ResolveCheckoutDebitAsync(fixture.UserId, fixture.Order.Id.Value, 80, deductKey, true, Arg.Any<CancellationToken>())
            .Returns(new CheckoutDebitResolutionResult(CheckoutDebitResolutionStatus.Applied, 420, ""));
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>())
            .Returns((true, ""));

        var refundCommits = new List<OrderStatus>();
        fixture.Context.SavedChanges += (_, _) =>
        {
            if (fixture.Context.CheckoutAttempts.Local.Any(a => a.DebitState == CheckoutDebitState.Refunded))
                refundCommits.Add(fixture.Context.Orders.Local.Single().Status);
        };
        (await fixture.CancelUncertainDebitAsync()).IsSuccess.Should().BeTrue();
        refundCommits.Should().NotBeEmpty().And.OnlyContain(status => status == OrderStatus.Failed);
        await fixture.Loyalty.Received(1).RefundPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>());
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, ct);

        var retry = await fixture.CheckoutAsync(usePoints: true);
        retry.Error.Code.Should().Be("Order.InvalidState");
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, ct);
    }

    [Fact]
    public async Task RefundInterrupted_Recovers_Durable_Compensation_With_Same_Key_And_Closes_Once_Confirmed()
    {
        await using var fixture = await DebitFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        var refundKey = DeterministicGuid.Create($"refund-{fixture.Order.Id.Value}").ToString();

        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 75, 125m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((true, 125, ""));
        fixture.Payment.ProcessPaymentAsync(125m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Failure("declined"));

        var committedDeclines = new List<CheckoutDebitState>();
        fixture.Context.SavedChanges += (_, _) =>
        {
            var attempt = fixture.Context.CheckoutAttempts.Local.SingleOrDefault();
            if (attempt?.PaymentState == CheckoutPaymentState.Declined)
                committedDeclines.Add(attempt.DebitState);
        };
        bool refundIntentPersistedBeforeRpc = false;
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
                refundIntentPersistedBeforeRpc = attempt.DebitState == CheckoutDebitState.RefundPending
                    && attempt.RefundKey == refundKey
                    && attempt.DebitPoints == 75;
                throw new TimeoutException("refund response lost after loyalty commit");
            });

        var declined = await fixture.CheckoutAsync(usePoints: true);
        declined.Error.Code.Should().Be("Payment.Failed");
        committedDeclines.First().Should().Be(CheckoutDebitState.RefundPending);
        refundIntentPersistedBeforeRpc.Should().BeTrue();

        fixture.Context.ChangeTracker.Clear();
        var pendingAttempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        pendingAttempt.DebitState.Should().Be(CheckoutDebitState.RefundPending);
        pendingAttempt.ClosedAt.Should().BeNull();
        pendingAttempt.CompensationAttempts.Should().Be(1);
        pendingAttempt.NextRecoveryAtUtc.Should().NotBeNull();

        // Advance recovery schedule as if backoff elapsed and Loyalty replays original refund success.
        fixture.Context.Entry(pendingAttempt).Property(a => a.NextRecoveryAtUtc).CurrentValue = DateTime.UtcNow.AddMinutes(-1);
        await fixture.Context.SaveChangesAsync(ct);
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>())
            .Returns((true, ""));

        await fixture.RecoverPendingCompensationsAsync();

        fixture.Context.ChangeTracker.Clear();
        var recovered = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        recovered.DebitState.Should().Be(CheckoutDebitState.Refunded);
        recovered.ClosedAt.Should().NotBeNull();
        recovered.LastCompensationError.Should().BeNull();
        await fixture.Loyalty.Received(2).RefundPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefundInterrupted_Escalates_Permanent_Conflict_To_ReconciliationRequired()
    {
        await using var fixture = await DebitFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var deductKey = DeterministicGuid.Create($"deduct-{fixture.Order.Id.Value}").ToString();
        var refundKey = DeterministicGuid.Create($"refund-{fixture.Order.Id.Value}").ToString();

        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 75, 125m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, deductKey, Arg.Any<CancellationToken>())
            .Returns((true, 125, ""));
        fixture.Payment.ProcessPaymentAsync(125m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Failure("declined"));
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>())
            .Returns((false, "Idempotency key is already used for a different request"));

        await fixture.CheckoutAsync(usePoints: true);

        fixture.Context.ChangeTracker.Clear();
        var attempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        attempt.DebitState.Should().Be(CheckoutDebitState.ReconciliationRequired);
        attempt.ClosedAt.Should().BeNull();
        attempt.LastCompensationError.Should().Contain("Idempotency");

        // Recovery worker does not keep retrying a permanent conflict.
        await fixture.RecoverPendingCompensationsAsync();
        await fixture.Loyalty.Received(1).RefundPointsAsync(fixture.UserId, 75, fixture.Order.Id.Value, refundKey, Arg.Any<CancellationToken>());
    }

    private sealed class DebitFixture : IAsyncDisposable
    {
        public ApplicationDbContext Context { get; }
        public Guid UserId { get; } = Guid.NewGuid();
        public Session Session { get; private set; } = null!;
        public Seat Seat { get; private set; } = null!;
        public Order Order { get; private set; } = null!;
        public IPaymentService Payment { get; } = Substitute.For<IPaymentService>();
        public ILoyaltyService Loyalty { get; } = Substitute.For<ILoyaltyService>();
        public ISeatLockingService Locks { get; } = Substitute.For<ISeatLockingService>();
        public IGoldUpgradePricingService Gold { get; } = Substitute.For<IGoldUpgradePricingService>();
        public IPublishEndpoint Publisher { get; } = Substitute.For<IPublishEndpoint>();
        public ICurrentUserService CurrentUser { get; } = Substitute.For<ICurrentUserService>();

        private DebitFixture()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            Context = new DebitDbContext(options);
        }

        public static async Task<DebitFixture> CreateAsync()
        {
            var fixture = new DebitFixture();
            fixture.CurrentUser.UserId.Returns(fixture.UserId);
            var hall = Hall.Create(EntityId<Hall>.New(), "Debit test hall");
            var seatType = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
            fixture.Seat = Seat.New(EntityId<Seat>.New(), "A", 1, 1, 1, SeatStatus.Active, hall.Id, seatType.Id);
            hall.ApplyLayout([fixture.Seat]);
            var pricing = Pricing.New(EntityId<Pricing>.New(), "Debit test pricing");
            fixture.Session = Session.Create(EntityId<Session>.New(), DateTime.UtcNow.AddDays(2),
                DateTime.UtcNow.AddDays(2).AddHours(2), EntityId<Movie>.New(), hall.Id, pricing.Id, true);
            fixture.Order = OrderTicketFixture.CreateAndTrack(
                fixture.Context, fixture.UserId, fixture.Session, [fixture.Seat],
                new Dictionary<EntityId<Seat>, decimal> { [fixture.Seat.Id] = 200m },
                TicketStatus.Reserved);
            fixture.Context.Halls.Add(hall);
            fixture.Context.SeatTypes.Add(seatType);
            fixture.Context.Pricings.Add(pricing);
            fixture.Context.Sessions.Add(fixture.Session);
            await fixture.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
            return fixture;
        }

        public Task<Result<Guid>> CheckoutAsync(bool gold = false, bool usePoints = false, string? idempotencyKey = null)
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance);
            return orchestrator.ProcessCheckoutAsync(
                UserId, Order.Id.Value, gold, usePoints, "token",
                TestContext.Current.CancellationToken, null, idempotencyKey);
        }

        public Task<Result<Guid>> CancelUncertainDebitAsync()
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance);
            return orchestrator.CancelUncertainDebitAsync(UserId, Order.Id.Value, TestContext.Current.CancellationToken);
        }

        public Task RecoverPendingCompensationsAsync()
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance);
            return orchestrator.RecoverPendingCompensationsAsync(TestContext.Current.CancellationToken);
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private sealed class DebitDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
