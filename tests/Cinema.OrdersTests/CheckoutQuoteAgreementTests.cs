using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Payments;
using Cinema.Application.Orders.Commands.CreateOrder;
using Cinema.Application.Orders.Commands.StartCheckout;
using Cinema.Application.Orders.Queries.CalculateCheckoutPreview;
using Cinema.Application.Orders.Services;
using Cinema.Application.Services;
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

public class CheckoutQuoteAgreementTests
{
    [Fact]
    public async Task QuoteChanged_Rejects_149_And_74_Boundaries_And_Confirms_150_Minus_75()
    {
        await using var fixture149 = await QuoteFixture.CreateAsync(149m);
        fixture149.Loyalty.CalculateDiscountAsync(fixture149.UserId, 149m, Arg.Any<CancellationToken>())
            .Returns((false, 0, 149m));
        var preview149 = await fixture149.PreviewAsync(usePoints: true);
        preview149.IsSuccess.Should().BeTrue();
        preview149.Value.CanCheckout.Should().BeFalse();
        preview149.Value.FinalAmountToPay.Should().Be(149m);
        var checkout149 = await fixture149.StartCheckoutAsync(usePoints: true, quoteId: preview149.Value.QuoteId, idempotencyKey: "k-149");
        checkout149.Error.Code.Should().Be("Order.QuoteChanged");
        await fixture149.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);

        await using var fixture150 = await QuoteFixture.CreateAsync(150m);
        fixture150.Loyalty.CalculateDiscountAsync(fixture150.UserId, 150m, Arg.Any<CancellationToken>())
            .Returns((false, 0, 150m));
        var preview74 = await fixture150.PreviewAsync(usePoints: true);
        preview74.Value.CanCheckout.Should().BeFalse();
        var checkout74 = await fixture150.StartCheckoutAsync(usePoints: true, quoteId: preview74.Value.QuoteId, idempotencyKey: "k-74");
        checkout74.Error.Code.Should().Be("Order.QuoteChanged");
        await fixture150.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);

        fixture150.Loyalty.CalculateDiscountAsync(fixture150.UserId, 150m, Arg.Any<CancellationToken>())
            .Returns((true, 75, 75m));
        fixture150.Loyalty.DeductPointsAsync(fixture150.UserId, 75, fixture150.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, 0, ""));
        fixture150.Payment.ProcessPaymentAsync(75m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Success("tx-150"));

        var preview75 = await fixture150.PreviewAsync(usePoints: true);
        preview75.Value.CanCheckout.Should().BeTrue();
        preview75.Value.LoyaltyPoints.PointsToDeduct.Should().Be(75);
        preview75.Value.FinalAmountToPay.Should().Be(75m);
        preview75.Value.QuoteId.Should().NotBeNull();
        await fixture150.Loyalty.DidNotReceiveWithAnyArgs().DeductPointsAsync(default, default, default, default!, default);
        await fixture150.Loyalty.DidNotReceiveWithAnyArgs().UseGoldUpgradeAsync(default, default, default);

        var ok = await fixture150.StartCheckoutAsync(usePoints: true, quoteId: preview75.Value.QuoteId, idempotencyKey: "k-75");
        ok.IsSuccess.Should().BeTrue();
        await fixture150.Payment.Received(1).ProcessPaymentAsync(75m, "UAH", "token", Arg.Any<CancellationToken>());
        await fixture150.Loyalty.Received(1).DeductPointsAsync(fixture150.UserId, 75, fixture150.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QuoteChanged_On_Balance_Drop_Returns_Updated_Quote_Preserves_Ttl_And_Requires_New_Key()
    {
        await using var fixture = await QuoteFixture.CreateAsync(200m);
        var originalBookingDate = fixture.Order.BookingDate;
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 100m));

        var preview = await fixture.PreviewAsync(usePoints: true);
        preview.IsSuccess.Should().BeTrue();
        var originalQuoteId = preview.Value.QuoteId!.Value;

        // Balance drops between preview and checkout: 100 -> 80 points.
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));

        var changed = await fixture.StartCheckoutAsync(usePoints: true, quoteId: originalQuoteId, idempotencyKey: "key-1");
        changed.IsFailure.Should().BeTrue();
        changed.Error.Code.Should().Be("Order.QuoteChanged");
        var updatedPreview = changed.Error.Metadata.Should().BeOfType<CheckoutPreviewDto>().Subject;
        updatedPreview.QuoteId.Should().NotBeNull().And.NotBe(originalQuoteId);
        updatedPreview.FinalAmountToPay.Should().Be(120m);
        updatedPreview.LoyaltyPoints.PointsToDeduct.Should().Be(80);
        updatedPreview.CanCheckout.Should().BeTrue();

        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);
        await fixture.Loyalty.DidNotReceiveWithAnyArgs().DeductPointsAsync(default, default, default, default!, default);

        fixture.Context.ChangeTracker.Clear();
        var pending = await fixture.Context.Orders.SingleAsync(TestContext.Current.CancellationToken);
        pending.Status.Should().Be(OrderStatus.Pending);
        pending.BookingDate.Should().Be(originalBookingDate);

        // Reusing the same Idempotency-Key with the new QuoteId must conflict.
        var conflict = await fixture.StartCheckoutAsync(usePoints: true, quoteId: updatedPreview.QuoteId, idempotencyKey: "key-1");
        conflict.Error.Code.Should().Be("Order.IdempotencyConflict");
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);

        // Confirming with a new Idempotency-Key and updated QuoteId succeeds.
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 80, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, 0, ""));
        fixture.Payment.ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Success("tx-120"));

        var confirmed = await fixture.StartCheckoutAsync(usePoints: true, quoteId: updatedPreview.QuoteId, idempotencyKey: "key-2");
        confirmed.IsSuccess.Should().BeTrue();
        fixture.Context.ChangeTracker.Clear();
        var oldReplay = await fixture.StartCheckoutAsync(usePoints: true, quoteId: originalQuoteId, idempotencyKey: "key-1");
        oldReplay.Error.Code.Should().Be("Order.QuoteChanged");
        oldReplay.Error.Metadata.Should().BeEquivalentTo(updatedPreview);
        (await fixture.Context.CheckoutAttempts.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
        await fixture.Payment.Received(1).ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QuoteChanged_Triggers_Even_When_Price_Becomes_Cheaper()
    {
        await using var fixture = await QuoteFixture.CreateAsync(200m);
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));
        var preview = await fixture.PreviewAsync(usePoints: true);

        // User earned more points -> checkout is now cheaper (100 instead of 120), still requires re-consent per D1.1.
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 100m));

        var result = await fixture.StartCheckoutAsync(usePoints: true, quoteId: preview.Value.QuoteId, idempotencyKey: "k-cheaper");
        result.Error.Code.Should().Be("Order.QuoteChanged");
        var updated = result.Error.Metadata.Should().BeOfType<CheckoutPreviewDto>().Subject;
        updated.FinalAmountToPay.Should().Be(100m);
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task QuoteChanged_Triggers_When_Final_Amount_Is_Unchanged_But_Discount_Breakdown_Differs()
    {
        await using var fixture = await QuoteFixture.CreateAsync(500m);
        fixture.Loyalty.GetUserLoyaltyProfileAsync(fixture.UserId, Arg.Any<CancellationToken>())
            .Returns(new LoyaltyProfileDto(300, 5000, 5000, 20, "GOLD", null, null, false, true));
        fixture.Gold.CalculateAsync(Arg.Any<Session>(), Arg.Any<IReadOnlyCollection<GoldUpgradeTicketPrice>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoldUpgradePricingQuote(true, 400m, 100m, fixture.Seat.Id.Value, 500m, 400m, null)));
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 400m, Arg.Any<CancellationToken>())
            .Returns((true, 200, 200m));

        var preview = await fixture.PreviewAsync(gold: true, usePoints: true);
        preview.Value.FinalAmountToPay.Should().Be(200m);
        preview.Value.GoldUpgrade.DiscountAmount.Should().Be(100m);
        preview.Value.LoyaltyPoints.PointsToDeduct.Should().Be(200);

        // Same final total (200), but GOLD discount is 200 and points is 100.
        fixture.Gold.CalculateAsync(Arg.Any<Session>(), Arg.Any<IReadOnlyCollection<GoldUpgradeTicketPrice>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoldUpgradePricingQuote(true, 300m, 200m, fixture.Seat.Id.Value, 500m, 300m, null)));
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 300m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 200m));

        var result = await fixture.StartCheckoutAsync(gold: true, usePoints: true, quoteId: preview.Value.QuoteId, idempotencyKey: "k-breakdown");
        result.Error.Code.Should().Be("Order.QuoteChanged");
        await fixture.Loyalty.DidNotReceiveWithAnyArgs().UseGoldUpgradeAsync(default, default, default);
        await fixture.Loyalty.DidNotReceiveWithAnyArgs().DeductPointsAsync(default, default, default, default!, default);
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task CreateOrder_Route_Verifies_Quote_And_Rejects_Key_Reuse_With_Different_QuoteId()
    {
        await using var fixture = await QuoteFixture.CreateAsync(200m, reserveInitialOrder: false);
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 100m));

        var preview = await fixture.PreviewAsync(usePoints: true, forExistingOrder: false);
        preview.IsSuccess.Should().BeTrue();
        var q1 = preview.Value.QuoteId!.Value;

        // Balance drops before POST /api/orders.
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 200m, Arg.Any<CancellationToken>())
            .Returns((true, 80, 120m));

        var first = await fixture.CreateOrderAsync(usePoints: true, quoteId: q1, idempotencyKey: "create-k1");
        first.Error.Code.Should().Be("Order.QuoteChanged");
        var q2 = first.Error.Metadata.Should().BeOfType<CheckoutPreviewDto>().Subject;
        q2.QuoteId.Should().NotBeNull();
        q2.OrderId.Should().NotBeNull();
        await fixture.Payment.DidNotReceiveWithAnyArgs().ProcessPaymentAsync(default, default!, default!, default);

        // Same key with new QuoteId conflicts on POST /api/orders.
        var conflict = await fixture.CreateOrderAsync(usePoints: true, quoteId: q2.QuoteId, idempotencyKey: "create-k1");
        conflict.Error.Code.Should().Be("Order.IdempotencyConflict");

        // New key with updated QuoteId confirms the existing pending reservation cleanly.
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 80, q2.OrderId!.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, 0, ""));
        fixture.Payment.ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>())
            .Returns(PaymentResult.Success("tx-create-120"));

        var confirmed = await fixture.CreateOrderAsync(usePoints: true, quoteId: q2.QuoteId, idempotencyKey: "create-k2");
        confirmed.IsSuccess.Should().BeTrue();
        confirmed.Value.Should().Be(q2.OrderId.Value);
        fixture.Context.ChangeTracker.Clear();
        var oldReplay = await fixture.CreateOrderAsync(usePoints: true, quoteId: q1, idempotencyKey: "create-k1");
        oldReplay.Error.Code.Should().Be("Order.QuoteChanged");
        oldReplay.Error.Metadata.Should().BeEquivalentTo(q2);
        (await fixture.Context.CheckoutAttempts.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
        await fixture.Payment.Received(1).ProcessPaymentAsync(120m, "UAH", "token", Arg.Any<CancellationToken>());
    }

    private sealed class QuoteFixture : IAsyncDisposable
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
        public IPriceCalculator PriceCalculator { get; } = Substitute.For<IPriceCalculator>();
        public ISeatTypeProvider SeatTypeProvider { get; } = Substitute.For<ISeatTypeProvider>();
        public ICurrentUserService CurrentUser { get; } = Substitute.For<ICurrentUserService>();

        private QuoteFixture()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            Context = new QuoteDbContext(options);
        }

        public static async Task<QuoteFixture> CreateAsync(decimal ticketPrice, bool reserveInitialOrder = true)
        {
            var fixture = new QuoteFixture();
            fixture.CurrentUser.UserId.Returns(fixture.UserId);
            var hall = Hall.Create(EntityId<Hall>.New(), "Quote test hall");
            var seatType = SeatType.New(EntityId<SeatType>.New(), "Premium", null);
            fixture.Seat = Seat.New(EntityId<Seat>.New(), "A", 1, 1, 1, SeatStatus.Active, hall.Id, seatType.Id);
            hall.ApplyLayout([fixture.Seat]);
            var pricing = Pricing.New(EntityId<Pricing>.New(), "Quote test pricing");
            fixture.Session = Session.Create(EntityId<Session>.New(), DateTime.UtcNow.AddDays(2),
                DateTime.UtcNow.AddDays(2).AddHours(2), EntityId<Movie>.New(), hall.Id, pricing.Id, true);

            fixture.PriceCalculator.CalculatePrice(Arg.Any<Pricing>(), seatType.Id, Arg.Any<DateTime>()).Returns(ticketPrice);
            fixture.SeatTypeProvider.GetName(seatType.Id).Returns("Premium");
            fixture.Locks.ValidateAndExtendLockAsync(fixture.Session.Id.Value, fixture.Seat.Id.Value, fixture.UserId, Arg.Any<CancellationToken>())
                .Returns(true);

            fixture.Context.Halls.Add(hall);
            fixture.Context.SeatTypes.Add(seatType);
            fixture.Context.Pricings.Add(pricing);
            fixture.Context.Sessions.Add(fixture.Session);
            if (reserveInitialOrder)
            {
                fixture.Order = OrderTicketFixture.CreateAndTrack(
                    fixture.Context, fixture.UserId, fixture.Session, [fixture.Seat],
                    new Dictionary<EntityId<Seat>, decimal> { [fixture.Seat.Id] = ticketPrice },
                    TicketStatus.Reserved);
            }
            await fixture.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
            return fixture;
        }

        public Task<Result<CheckoutPreviewDto>> PreviewAsync(bool gold = false, bool usePoints = false, bool forExistingOrder = true)
        {
            var handler = new CalculateCheckoutPreviewQueryHandler(
                Context, CurrentUser, Loyalty, PriceCalculator, Gold, SeatTypeProvider,
                NullLogger<CalculateCheckoutPreviewQueryHandler>.Instance);
            return handler.Handle(
                new CalculateCheckoutPreviewQuery(Session.Id.Value, [Seat.Id.Value], usePoints, gold, forExistingOrder ? Order.Id.Value : null),
                TestContext.Current.CancellationToken);
        }

        public Task<Result<Guid>> StartCheckoutAsync(bool gold = false, bool usePoints = false, Guid? quoteId = null, string? idempotencyKey = null)
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance);
            var handler = new StartCheckoutCommandHandler(CurrentUser, orchestrator);
            return handler.Handle(
                new StartCheckoutCommand(Order.Id.Value, "token", usePoints, gold, quoteId, idempotencyKey),
                TestContext.Current.CancellationToken);
        }

        public Task<Result<Guid>> CreateOrderAsync(bool gold = false, bool usePoints = false, Guid? quoteId = null, string? idempotencyKey = null)
        {
            var orchestrator = new OrderCheckoutOrchestrator(
                Context, Loyalty, Payment.AsProvider(), Locks, Gold, Publisher,
                NullLogger<OrderCheckoutOrchestrator>.Instance);
            var reservationService = Substitute.For<IOrderReservationService>();
            reservationService.ReserveOrderAsync(UserId, Session.Id.Value, Arg.Any<List<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var price = PriceCalculator.CalculatePrice(Session.Pricing!, Seat.SeatTypeId, Session.StartTime);
                    Order = OrderTicketFixture.CreateAndTrack(
                        Context, UserId, Session, [Seat],
                        new Dictionary<EntityId<Seat>, decimal> { [Seat.Id] = price },
                        TicketStatus.Reserved);
                    await Context.SaveChangesAsync(call.Arg<CancellationToken>());
                    return Result.Success(Order.Id.Value);
                });
            var handler = new CreateOrderCommandHandler(
                reservationService, CurrentUser, Locks, orchestrator,
                NullLogger<CreateOrderCommandHandler>.Instance, Context);
            return handler.Handle(new CreateOrderCommand
            {
                SessionId = Session.Id.Value,
                SeatIds = [Seat.Id.Value],
                PaymentToken = "token",
                UseLoyaltyPoints = usePoints,
                ApplyGoldUpgrade = gold,
                QuoteId = quoteId,
                IdempotencyKey = idempotencyKey
            }, TestContext.Current.CancellationToken);
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private sealed class QuoteDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
