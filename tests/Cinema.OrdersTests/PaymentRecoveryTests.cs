using Cinema.Application.Common.Constants;
using Cinema.Application.Orders.Commands.CancelOrder;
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
    public Task Duplicate_webhook_recovers_a_single_charge_once() => VerifyWebhookReplayAsync(false);

    [Fact]
    public Task Stale_decline_webhook_preserves_confirmed_payment() => VerifyWebhookReplayAsync(true);

    private static async Task VerifyWebhookReplayAsync(bool staleDecline)
    {
        var start = DateTime.UtcNow.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.OutcomeUnknown");
        var charge = (await fixture.MockProvider.ListSnapshotAsync(ct)).Payments.Single();
        var success = new NormalizedPaymentWebhookEvent("success", PaymentWebhookOperationType.Payment,
            charge.IdempotencyKey, charge.ProviderPaymentId, PaymentProviderStatus.Succeeded,
            charge.Amount, charge.Currency, charge.OccurredAtUtc);
        await fixture.CreateOrchestrator().ReconcileWebhookAsync(success, ct);
        fixture.Context.ChangeTracker.Clear();
        (await fixture.Context.Orders.SingleAsync(ct)).Status.Should().Be(OrderStatus.Paid);

        var replay = staleDecline
            ? new NormalizedPaymentWebhookEvent("stale", PaymentWebhookOperationType.Payment,
                charge.IdempotencyKey, charge.ProviderPaymentId, PaymentProviderStatus.Declined,
                charge.Amount, charge.Currency, charge.OccurredAtUtc.AddSeconds(-1))
            : success;
        await fixture.CreateOrchestrator().ReconcileWebhookAsync(replay, ct);
        fixture.Context.ChangeTracker.Clear();
        var paid = await fixture.Context.Orders.SingleAsync(ct);
        paid.Status.Should().Be(OrderStatus.Paid);
        paid.PaymentTransactionId.Should().Be(charge.ProviderPaymentId);
        (await fixture.Context.Tickets.SingleAsync(ct)).TicketStatus.Should().Be(TicketStatus.Valid);
        (await fixture.Context.CheckoutAttempts.SingleAsync(ct)).PaymentState.Should().Be(CheckoutPaymentState.Succeeded);
        (await fixture.MockProvider.ListSnapshotAsync(ct)).Payments.Should().ContainSingle();
        await fixture.Publisher.Received(1).Publish(Arg.Any<TicketPurchasedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SuccessThenCrash_Recovers_Single_Paid_Order_Within_Window_And_Replays_After_EndTime()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        // Provider committed payment, but local checkout crashed with Unknown outcome before Paid.
        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);

        var initial = await fixture.CheckoutAsync();
        initial.Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        attempt.PaymentKey.Should().NotBeNullOrWhiteSpace();
        attempt.PaymentState.Should().Be(CheckoutPaymentState.Unknown);

        // Read the decision recorded by checkout without manually creating another payment.
        var providerPaid = await fixture.MockProvider.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(attempt.Id, attempt.PaymentKey!, null, 100m, "UAH"), ct);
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
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);

        (await fixture.CheckoutAsync(gold: true, usePoints: true)).Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        var providerPaid = await fixture.MockProvider.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(attempt.Id, attempt.PaymentKey!, null, 50m, "UAH"), ct);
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

        await fixture.RecoverTechnicalRefundsAsync();
        fixture.Clock.SetUtcNow(end.AddMinutes(2));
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
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterDecline);

        (await fixture.CheckoutAsync(gold: true, usePoints: true)).Error.Code.Should().Be("Payment.OutcomeUnknown");

        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        var declined = await fixture.MockProvider.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(attempt.Id, attempt.PaymentKey!, null, 50m, "UAH"), ct);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_Unknown_Debit_Releases_Gold_Only_After_Resolution(bool applied)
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
            .Returns((false, 0, "Loyalty service error: Unavailable"));
        fixture.Loyalty.ResolveCheckoutDebitAsync(fixture.UserId, fixture.Order.Id.Value, 30, deductKey, true, Arg.Any<CancellationToken>())
            .Returns(new CheckoutDebitResolutionResult(applied ? CheckoutDebitResolutionStatus.Applied :
                CheckoutDebitResolutionStatus.ClosedWithoutDebit, 0, ""));
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, refundPointsKey, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        fixture.Loyalty.RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>())
            .Returns((true, ""));
        (await fixture.CheckoutAsync(true, true)).Error.Code.Should().Be("Loyalty.DebitOutcomeUnknown");
        await fixture.Loyalty.DidNotReceive().RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>());
        var worker = fixture.CreateOrchestrator();
        (await worker.CancelUncertainDebitAsync(fixture.UserId, fixture.Order.Id.Value, ct)).IsSuccess.Should().BeTrue();
        await worker.RecoverGoldCheckoutsAsync(ct);
        var saved = await fixture.Context.Orders.AsNoTracking().SingleAsync(ct);
        saved.GoldPaymentOutcomeUnknown.Should().BeFalse();
        saved.GoldCheckoutState.Should().Be(GoldCheckoutState.Compensated);
        await fixture.Loyalty.Received(1).RollbackGoldUpgradeAsync(fixture.UserId, fixture.Order.Id.Value, Arg.Any<CancellationToken>());
        await fixture.Loyalty.Received(applied ? 1 : 0).RefundPointsAsync(fixture.UserId, 30, fixture.Order.Id.Value, refundPointsKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Frozen_Reward_Requires_Durable_Start_Before_Dispatch_And_Retains_Unknown()
    {
        var now = DateTime.UtcNow;
        await using var fixture = await RecoveryFixture.CreateAsync(now.AddHours(1), now.AddHours(3));
        fixture.Clock.SetUtcNow(now);
        fixture.Policy.PrepareRewardSnapshots = true;
        var snapshot = new FrozenReward(Guid.NewGuid(), "D5-v1", now, now.AddMinutes(15), "GOLD", 500, 10000, 5, false, 0, "PREPARED");
        fixture.Loyalty.PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        fixture.Loyalty.TransitionRewardAsync(Arg.Any<RewardTransition>(), Arg.Any<CancellationToken>())
            .Returns(call => {
                call.Arg<RewardTransition>().Action.Should().Be("START");
                fixture.Context.CheckoutAttempts.AsNoTracking().Single().RewardSnapshotId.Should().Be(snapshot.SnapshotId);
                return new RewardDecision(snapshot.SnapshotId, "STARTED", now);
            });
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.OutcomeUnknown");
        var saved = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        saved.RewardStartedAtUtc.Should().Be(now);
        saved.RewardSnapshotJson.Should().Contain("D5-v1");
        await fixture.RecoverPendingPaymentsAsync();
        await fixture.Loyalty.Received(1).PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>());
        await fixture.Loyalty.Received(1).TransitionRewardAsync(Arg.Any<RewardTransition>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Frozen_Reward_Releases_After_Proven_Decline_Once()
    {
        var now = DateTime.UtcNow;
        await using var fixture = await RecoveryFixture.CreateAsync(now.AddHours(1), now.AddHours(3));
        fixture.Clock.SetUtcNow(now);
        fixture.Policy.PrepareRewardSnapshots = true;
        var snapshot = new FrozenReward(Guid.NewGuid(), "D5-v1", now, now.AddMinutes(15), "BRONZE", 300, 10000, 3, false, 0, "PREPARED");
        fixture.Loyalty.PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        fixture.Loyalty.TransitionRewardAsync(Arg.Any<RewardTransition>(), Arg.Any<CancellationToken>())
            .Returns(new RewardDecision(snapshot.SnapshotId, "STARTED", now), new RewardDecision(snapshot.SnapshotId, "RELEASED", now));
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.Decline);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.Failed");
        var ct = TestContext.Current.CancellationToken;
        await fixture.CreateOrchestrator().RecoverPendingCompensationsAsync(ct);
        await fixture.CreateOrchestrator().RecoverPendingCompensationsAsync(ct);
        await fixture.Loyalty.Received(1).TransitionRewardAsync(Arg.Is<RewardTransition>(r => r.Action == "DECLINED"), Arg.Any<CancellationToken>());
        (await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct)).RewardReleased.Should().BeTrue();
    }

    [Fact]
    public async Task Booking_Expires_During_Final_Ticket_Check_Blocks_Dispatch()
    {
        var now = DateTime.UtcNow;
        await using var fixture = await RecoveryFixture.CreateAsync(now.AddHours(1), now.AddHours(3));
        fixture.Clock.SetUtcNow(now);
        fixture.Policy.PrepareRewardSnapshots = true;
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();
        var snapshot = new FrozenReward(Guid.NewGuid(), "D5-v1", now, now.AddMinutes(15), "BRONZE", 300, 10000, 3, false, 0, "PREPARED");
        fixture.Loyalty.PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        fixture.Loyalty.TransitionRewardAsync(Arg.Any<RewardTransition>(), Arg.Any<CancellationToken>())
            .Returns(call => {
                if (call.Arg<RewardTransition>().Action != "START")
                    return new RewardDecision(snapshot.SnapshotId, "RELEASED", now);
                var expiry = fixture.Order.BookingDate.AddMinutes(15);
                var firstRead = true;
                fixture.Clock.Override = () => {
                    if (!firstRead) return expiry;
                    firstRead = false;
                    return expiry.AddTicks(-1);
                };
                return new RewardDecision(snapshot.SnapshotId, "STARTED", now);
            });
        (await fixture.CheckoutAsync()).IsFailure.Should().BeTrue();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Expired_Reward_Prevents_Provider_Dispatch()
    {
        var now = DateTime.UtcNow;
        await using var fixture = await RecoveryFixture.CreateAsync(now.AddHours(1), now.AddHours(3));
        fixture.Clock.SetUtcNow(now);
        fixture.Policy.PrepareRewardSnapshots = true;
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();
        var snapshot = new FrozenReward(Guid.NewGuid(), "D5-v1", now.AddMinutes(-15), now, "BRONZE", 300, 10000, 3, false, 0, "PREPARED");
        fixture.Loyalty.PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        (await fixture.CheckoutAsync()).IsFailure.Should().BeTrue();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Closed_Decline_Replays_Identical_Public_Error_Without_Provider_Detail()
    {
        var start = DateTime.UtcNow.AddHours(2);
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        var ct = TestContext.Current.CancellationToken;
        var provider = Substitute.For<IPaymentProviderAdapter>();
        fixture.ProviderOverride = provider;
        provider.CreatePaymentAsync(Arg.Any<CreatePaymentProviderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PaymentProviderResult(PaymentProviderStatus.Declined, ErrorMessage: "private provider detail"));
        Task<Result<Guid>> Pay() => fixture.CreateOrchestrator().ProcessCheckoutAsync(
            fixture.UserId, fixture.Order.Id.Value, false, false, "token", ct, idempotencyKey: "declined-replay");
        var original = await Pay();
        var replay = await Pay();
        original.Error.Code.Should().Be("Payment.Failed");
        replay.Error.Should().BeEquivalentTo(original.Error);
        original.Error.Description.Should().NotContain("private");
        await provider.Received(1).CreatePaymentAsync(Arg.Any<CreatePaymentProviderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_Or_Cancelled_Session_Prevents_Dispatch(bool missing)
    {
        var start = DateTime.UtcNow.AddHours(2);
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();
        fixture.Context.ChangeTracker.Clear();
        var session = await fixture.Context.Sessions.SingleAsync(TestContext.Current.CancellationToken);
        if (missing) fixture.Context.Sessions.Remove(session);
        else session.Cancel(start.AddHours(-1));
        await fixture.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        (await fixture.CheckoutAsync()).IsFailure.Should().BeTrue();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Pending_First_Hundred_Do_Not_Starve_Next_Payment()
    {
        var now = DateTime.UtcNow;
        await using var fixture = await RecoveryFixture.CreateAsync(now.AddHours(1), now.AddHours(2));
        fixture.Clock.SetUtcNow(now);
        var provider = Substitute.For<IPaymentProviderAdapter>();
        fixture.ProviderOverride = provider;
        provider.GetPaymentStatusAsync(Arg.Any<GetPaymentStatusRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PaymentProviderResult(PaymentProviderStatus.Pending));
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 101; i++)
        {
            var order = Order.New(EntityId<Order>.New(), 50m, fixture.UserId, fixture.Order.SessionId);
            var attempt = CheckoutAttempt.Start(order, false, false, nowUtc: now.AddMinutes(-1));
            attempt.BeginPaymentDispatch(order, $"payment-{i}", 50m, "UAH", now);
            fixture.Context.Orders.Add(order);
            fixture.Context.CheckoutAttempts.Add(attempt);
        }
        await fixture.Context.SaveChangesAsync(ct);
        await fixture.RecoverPendingPaymentsAsync();
        await fixture.RecoverPendingPaymentsAsync();
        await provider.Received(101).GetPaymentStatusAsync(Arg.Any<GetPaymentStatusRequest>(), Arg.Any<CancellationToken>());
        (await fixture.Context.CheckoutAttempts.CountAsync(a => a.PaymentRecoveryAttempts == 1, ct)).Should().Be(101);
    }

    [Fact]
    public async Task Debit_Response_At_StartTime_Refunds_Without_Charging()
    {
        var start = DateTime.UtcNow.AddHours(2);
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 100m, Arg.Any<CancellationToken>())
            .Returns((true, 40, 60m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 40, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { fixture.Clock.SetUtcNow(start); return (true, 60, ""); });
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 40, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, ""));
        (await fixture.CheckoutAsync(usePoints: true)).IsFailure.Should().BeTrue();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();
        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        attempt.DebitState.Should().Be(CheckoutDebitState.Refunded);
        attempt.PaymentStartedAtUtc.Should().BeNull();
    }

    [Theory]
    [InlineData(PaymentProviderStatus.Unknown)]
    [InlineData(PaymentProviderStatus.Succeeded)]
    [InlineData(PaymentProviderStatus.Pending)]
    public async Task Technical_Refund_Requires_Matching_Evidence(PaymentProviderStatus result)
    {
        var start = DateTime.UtcNow.AddHours(2);
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        var ct = TestContext.Current.CancellationToken;
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.OutcomeUnknown");
        fixture.Clock.SetUtcNow(start.AddHours(3));
        await fixture.RecoverPendingPaymentsAsync();
        var provider = Substitute.For<IPaymentProviderAdapter>();
        fixture.ProviderOverride = provider;
        provider.GetRefundStatusAsync(Arg.Any<GetRefundStatusRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RefundProviderResult(result, "refund-id", result == PaymentProviderStatus.Succeeded ? 99m : 100m, "UAH"));
        await fixture.RecoverTechnicalRefundsAsync();
        await fixture.RecoverTechnicalRefundsAsync();
        await provider.DidNotReceiveWithAnyArgs().CreateRefundAsync(default!, ct);
        await provider.Received(1).GetRefundStatusAsync(Arg.Any<GetRefundStatusRequest>(), Arg.Any<CancellationToken>());
        var attempt = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        if (result == PaymentProviderStatus.Succeeded)
            attempt.PaymentState.Should().Be(CheckoutPaymentState.ReconciliationRequired);
        else
            attempt.NextRecoveryAtUtc.Should().BeAfter(fixture.Clock.GetUtcNow().UtcDateTime);
        if (result == PaymentProviderStatus.Pending) attempt.ProviderRefundId.Should().Be("refund-id");
    }

    [Fact]
    public async Task Technical_Refund_Restarts_After_Cash_Confirmation_Without_A_Second_Payment_Call()
    {
        var start = DateTime.UtcNow.AddHours(2);
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        var ct = TestContext.Current.CancellationToken;
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        await fixture.CheckoutAsync();
        fixture.Clock.SetUtcNow(start.AddHours(3));
        await fixture.RecoverPendingPaymentsAsync();
        var attempt = await fixture.Context.CheckoutAttempts.SingleAsync(ct);
        attempt.ConfirmTechnicalRefunded(await fixture.Context.Orders.SingleAsync(ct), "ref-id");
        await fixture.Context.SaveChangesAsync(ct);
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();
        await fixture.RecoverTechnicalRefundsAsync();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();
        (await fixture.Context.Orders.AsNoTracking().SingleAsync(ct)).Status.Should().Be(OrderStatus.Failed);
        (await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct)).ClosedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Technical_Refund_Holds_Birthday_Reward_Until_Cash_Refund_Confirmed_Then_Releases_Once()
    {
        var now = DateTime.UtcNow;
        var start = now.AddHours(1);
        var end = now.AddHours(3);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        fixture.Clock.SetUtcNow(now);
        fixture.Policy.PrepareRewardSnapshots = true;
        var snapshotId = Guid.NewGuid();
        var frozen = new FrozenReward(snapshotId, "D5-v1", now, now.AddMinutes(15), "BRONZE", 300, 10000, 6, true, 3, "PREPARED");
        fixture.Loyalty.PrepareRewardAsync(Arg.Any<RewardPreparation>(), Arg.Any<CancellationToken>()).Returns(frozen);
        fixture.Loyalty.TransitionRewardAsync(Arg.Is<RewardTransition>(r => r.Action == "START"), Arg.Any<CancellationToken>())
            .Returns(new RewardDecision(snapshotId, "STARTED", now));
        fixture.Loyalty.TransitionRewardAsync(Arg.Is<RewardTransition>(r => r.Action == "REFUNDED"), Arg.Any<CancellationToken>())
            .Returns(new RewardDecision(snapshotId, "RELEASED", end.AddMinutes(2)));

        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.OutcomeUnknown");

        // Late confirmation after EndTime -> TechnicalRefundPending; birthday reward MUST remain held.
        fixture.Clock.SetUtcNow(end.AddMinutes(1));
        await fixture.RecoverPendingPaymentsAsync();
        var blocked = await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct);
        blocked.PaymentState.Should().Be(CheckoutPaymentState.TechnicalRefundPending);
        blocked.RewardSnapshotId.Should().Be(snapshotId);
        blocked.RewardReleased.Should().BeFalse();

        // Lost refund ACK keeps TechnicalRefundPending -> RecoverPendingCompensations MUST NOT release birthday reward yet!
        await fixture.MockProvider.ConfigureBehaviorAsync(blocked.TechnicalRefundKey!, MockPaymentBehavior.RefundTimeoutAfterSuccess, ct);
        await fixture.RecoverTechnicalRefundsAsync();
        await fixture.CreateOrchestrator().RecoverPendingCompensationsAsync(ct);
        await fixture.Loyalty.DidNotReceive().TransitionRewardAsync(Arg.Is<RewardTransition>(r => r.Action == "REFUNDED"), Arg.Any<CancellationToken>());

        // Lookup confirms monetary refund -> TechnicalRefunded -> birthday reward released cleanly once with REFUNDED!
        fixture.Clock.SetUtcNow(end.AddMinutes(5));
        await fixture.RecoverTechnicalRefundsAsync();
        await fixture.CreateOrchestrator().RecoverPendingCompensationsAsync(ct);
        await fixture.CreateOrchestrator().RecoverPendingCompensationsAsync(ct);

        await fixture.Loyalty.Received(1).TransitionRewardAsync(
            Arg.Is<RewardTransition>(r => r.Action == "REFUNDED" && r.SnapshotId == snapshotId),
            Arg.Any<CancellationToken>());
        (await fixture.Context.CheckoutAttempts.AsNoTracking().SingleAsync(ct)).RewardReleased.Should().BeTrue();
    }

    [Fact]
    public async Task TechnicalRefund_ZeroCash_Skips_Provider_And_Restores_Bonuses()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var end = start.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, end);

        fixture.Clock.SetUtcNow(start.AddMinutes(-5));
        fixture.ProviderOverride = Substitute.For<IPaymentProviderAdapter>();

        // Order total 100, 100 points -> 0 cash.
        fixture.Loyalty.CalculateDiscountAsync(fixture.UserId, 100m, Arg.Any<CancellationToken>())
            .Returns((true, 100, 0m));
        fixture.Loyalty.DeductPointsAsync(fixture.UserId, 100, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, 0, ""));
        fixture.Context.SavedChanges += (_, _) =>
        {
            if (fixture.Context.CheckoutAttempts.Local.Any(a => a.PaymentState == CheckoutPaymentState.Succeeded))
                fixture.Clock.SetUtcNow(end.AddMinutes(5));
        };
        fixture.Loyalty.RefundPointsAsync(fixture.UserId, 100, fixture.Order.Id.Value, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((true, ""));

        (await fixture.CheckoutAsync(usePoints: true)).Error.Code.Should().Be("Order.LatePaymentOutsideGrace");

        await fixture.RecoverTechnicalRefundsAsync();
        fixture.ProviderOverride.ReceivedCalls().Should().BeEmpty();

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
        await fixture.QueueNextPaymentBehaviorAsync(MockPaymentBehavior.TimeoutAfterSuccess);
        (await fixture.CheckoutAsync()).Error.Code.Should().Be("Payment.OutcomeUnknown");
        fixture.Clock.SetUtcNow(end.AddMinutes(5));
        await fixture.RecoverPendingPaymentsAsync();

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
            new GetRefundStatusRequest(attemptAfter.Id, attemptBefore.TechnicalRefundKey!, null, attemptBefore.ProviderPaymentId!, 100m, "UAH"), ct);
        refundLookup.Status.Should().Be(PaymentProviderStatus.Unknown);
    }

    [Fact]
    public async Task Pending_refund_reserves_the_charge_and_recovers_after_an_outage()
    {
        var start = DateTime.UtcNow.AddHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await RecoveryFixture.CreateAsync(start, start.AddHours(2));
        var provider = fixture.MockProvider;
        var payment = await provider.CreatePaymentAsync(new(Guid.NewGuid(), "collect", 200, "UAH", "demo"), ct);
        payment.Status.Should().Be(PaymentProviderStatus.Succeeded);
        var refund = new CreateRefundProviderRequest(Guid.NewGuid(), "return", payment.ProviderPaymentId!, 200, "UAH");
        var lookup = new GetRefundStatusRequest(refund.OperationId, refund.RefundIdempotencyKey, null,
            refund.ProviderPaymentId, refund.Amount, refund.Currency);
        (await provider.GetRefundStatusAsync(lookup, ct)).ErrorCode.Should().Be("not_found");
        (await provider.CreateRefundAsync(refund with { Amount = 0 }, ct)).Status.Should().Be(PaymentProviderStatus.Declined);
        (await provider.CreateRefundAsync(refund with { Amount = 100 }, ct)).ErrorCode.Should().Be("refund_amount_mismatch");
        (await provider.CreateRefundAsync(refund with { ProviderPaymentId = "missing" }, ct)).Status.Should().Be(PaymentProviderStatus.Declined);
        await provider.ConfigureBehaviorAsync(refund.RefundIdempotencyKey, MockPaymentBehavior.RefundPending, ct);
        var pending = await provider.CreateRefundAsync(refund, ct);
        pending.Status.Should().Be(PaymentProviderStatus.Pending);
        (await provider.CreateRefundAsync(refund, ct)).ProviderRefundId.Should().Be(pending.ProviderRefundId);
        (await provider.CreateRefundAsync(refund with { Currency = "USD" }, ct)).ErrorCode.Should().Be("idempotency_conflict");
        (await provider.CreateRefundAsync(refund with { RefundIdempotencyKey = "duplicate" }, ct))
            .ErrorCode.Should().Be("charge_already_refunded");

        await provider.SetOutageAsync(true, ct);
        (await provider.CreateRefundAsync(refund, ct)).Status.Should().Be(PaymentProviderStatus.Unknown);
        (await provider.GetRefundStatusAsync(lookup, ct)).Status.Should().Be(PaymentProviderStatus.Unknown);
        await provider.SetOutageAsync(false, ct);
        (await provider.GetRefundStatusAsync(lookup with { ExpectedAmount = 201 }, ct)).ErrorCode.Should().Be("refund_mismatch");
        var recovered = await provider.GetRefundStatusAsync(lookup with
        {
            RefundIdempotencyKey = "", ProviderRefundId = pending.ProviderRefundId
        }, ct);
        recovered.Status.Should().Be(PaymentProviderStatus.Succeeded);
        recovered.ProviderRefundId.Should().Be(pending.ProviderRefundId);
        (await provider.CreateRefundAsync(refund, ct)).Status.Should().Be(PaymentProviderStatus.Succeeded);
    }

    private sealed class MutableClock(DateTime initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc));
        public Func<DateTimeOffset>? Override { get; set; }
        public override DateTimeOffset GetUtcNow() => Override?.Invoke() ?? _now;
        public void SetUtcNow(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    public static bool NoDemoCopy => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CINEMA_PAY06_COPY"));

    [Fact(Skip = "Requires disposable S7 clone", SkipWhen = nameof(NoDemoCopy))]
    public async Task Pay06_copy_recovers_exactly_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CINEMA_PAY06_COPY"));
        connection.Host.Should().Be("127.0.0.1");
        connection.Database.Should().StartWith("cinema_pay06_copy_");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection.ConnectionString, sql => sql.UseVector()).UseSnakeCaseNamingConvention().Options;
        await using var db = new ApplicationDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var attempt = await db.CheckoutAttempts.AsNoTracking().SingleAsync(
            a => a.PaymentKey != null && a.PaymentKey.EndsWith("-pay-06"), ct);
        attempt.PaymentState.Should().Be(CheckoutPaymentState.Unknown);
        var orderId = attempt.OrderId;
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct))
            .Status.Should().Be(OrderStatus.PaymentOutcomeUnknown);
        var clock = new MutableClock(attempt.PaymentStartedAtUtc!.Value.AddMinutes(7));
        await using var fixture = new RecoveryFixture(clock.GetUtcNow().UtcDateTime);
        fixture.LoadDemoState(Environment.GetEnvironmentVariable("CINEMA_PAY06_STATE")!);
        var provider = fixture.MockProvider;
        var charge = (await provider.ListSnapshotAsync(ct)).Payments.Single(p => p.IdempotencyKey == attempt.PaymentKey);
        var lookup = await provider.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(attempt.Id, charge.IdempotencyKey, null, charge.Amount, charge.Currency), ct);
        lookup.Status.Should().Be(PaymentProviderStatus.Succeeded);
        var orchestrator = new OrderCheckoutOrchestrator(db, fixture.Loyalty, provider, fixture.Locks,
            fixture.Gold, fixture.Publisher, NullLogger<OrderCheckoutOrchestrator>.Instance, clock, fixture.Policy);
        var notification = new NormalizedPaymentWebhookEvent("pay06", PaymentWebhookOperationType.Payment,
            charge.IdempotencyKey, charge.ProviderPaymentId, lookup.Status, charge.Amount, charge.Currency, charge.OccurredAtUtc);
        await orchestrator.ReconcileWebhookAsync(notification, ct);
        db.ChangeTracker.Clear();
        await orchestrator.ReconcileWebhookAsync(notification, ct);
        db.ChangeTracker.Clear();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct)).Status.Should().Be(OrderStatus.Paid);
        (await db.Tickets.CountAsync(t => t.OrderId == orderId && t.TicketStatus == TicketStatus.Valid, ct)).Should().Be(2);
        (await provider.ListSnapshotAsync(ct)).Payments.Count(p => p.IdempotencyKey == attempt.PaymentKey).Should().Be(1);
        await fixture.Publisher.Received(1).Publish(Arg.Any<TicketPurchasedEvent>(), Arg.Any<CancellationToken>());
        await tx.RollbackAsync(ct);
    }

    [Fact(Skip = "Requires disposable S7 clone", SkipWhen = nameof(NoDemoCopy))]
    public async Task Demo17_copy_admits_exactly_once_on_session_day()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CINEMA_PAY06_COPY"));
        connection.Host.Should().Be("127.0.0.1");
        connection.Database.Should().StartWith("cinema_pay06_copy_");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection.ConnectionString, sql => sql.UseVector()).UseSnakeCaseNamingConvention().Options;
        using var registry = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("CINEMA_DEMO_REGISTRY")!, ct));
        var scenario = registry.RootElement.GetProperty("demoScenarios").GetProperty("DEMO-17");
        var controllers = registry.RootElement.GetProperty("serviceAccounts").EnumerateArray()
            .Where(x => x.GetProperty("role").GetString() == "Controller")
            .Select(x => x.GetProperty("userId").GetGuid()).ToArray();
        controllers.Distinct().Should().HaveCount(2);
        var ticketId = scenario.GetProperty("ticketId").GetGuid();
        var clock = new MutableClock(scenario.GetProperty("scanAtUtc").GetDateTime());
        async Task<Result<string>> Scan(Guid controller)
        {
            await using var db = new ApplicationDbContext(options);
            var user = Substitute.For<ICurrentUserService>();
            user.UserId.Returns(controller);
            user.IsInRole(Roles.Controller).Returns(true);
            return await new ValidateTicketCommandHandler(db, clock, user, new CinemaAccessService(db))
                .Handle(new ValidateTicketCommand(ticketId), ct);
        }
        var results = await Task.WhenAll(controllers.Select(Scan));
        results.Count(x => x.IsSuccess).Should().Be(1);
        results.Single(x => x.IsFailure).Error.Code.Should().BeOneOf("Ticket.Used", "Ticket.Busy");
        (await Scan(controllers[0])).Error.Code.Should().Be("Ticket.Used");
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
        public IPaymentProviderAdapter? ProviderOverride { get; set; }
        public ILoyaltyService Loyalty { get; } = Substitute.For<ILoyaltyService>();
        public ISeatLockingService Locks { get; } = Substitute.For<ISeatLockingService>();
        public IGoldUpgradePricingService Gold { get; } = Substitute.For<IGoldUpgradePricingService>();
        public IPublishEndpoint Publisher { get; } = Substitute.For<IPublishEndpoint>();
        public ICurrentUserService CurrentUser { get; } = Substitute.For<ICurrentUserService>();

        public void LoadDemoState(string source)
        {
            Directory.CreateDirectory(_tempDir);
            File.Copy(source, Path.Combine(_tempDir, "state.json"));
        }

        public RecoveryFixture(DateTime start)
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

        public OrderCheckoutOrchestrator CreateOrchestrator() => new(
            Context, Loyalty, ProviderOverride ?? MockProvider, Locks, Gold, Publisher,
            NullLogger<OrderCheckoutOrchestrator>.Instance, Clock, Policy);

        public string Token { get; set; } = "token";
        public Task QueueNextPaymentBehaviorAsync(MockPaymentBehavior behavior, string? declineCode = null)
            => MockProvider.QueueNextPaymentScenarioAsync(new MockScenarioConfig(behavior, declineCode), TestContext.Current.CancellationToken);
        public Task<Result<Guid>> CheckoutAsync(bool gold = false, bool usePoints = false)
            => CreateOrchestrator().ProcessCheckoutAsync(UserId, Order.Id.Value, gold, usePoints, Token, TestContext.Current.CancellationToken);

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
