using System.Text.Json;
using Cinema.Application.Common.Interfaces;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cinema.OrdersTests;

/// <summary>
/// Shared contract test suite (D2 / T012) reusable by any real provider adapter in T031.
/// </summary>
public abstract class PaymentAdapterContractTestsBase : IAsyncLifetime
{
    protected IPaymentProviderAdapter Adapter { get; private set; } = null!;

    protected abstract IPaymentProviderAdapter CreateAdapter();
    protected abstract IPaymentProviderAdapter RecreateAdapterAfterRestart();
    protected abstract Task ScriptBehaviorAsync(string key, MockPaymentBehavior behavior);
    protected abstract Task CompleteRequiresActionAsync(string key, bool approved);
    protected abstract Task SetOutageAsync(bool outage);
    protected abstract string SignWebhook(string rawBody);
    protected virtual ValueTask CleanupAsync() => ValueTask.CompletedTask;

    public ValueTask InitializeAsync()
    {
        Adapter = CreateAdapter();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => CleanupAsync();

    [Fact]
    public async Task Only_One_Full_Refund_Even_With_Different_Keys()
    {
        var ct = TestContext.Current.CancellationToken;
        var paid = await Adapter.CreatePaymentAsync(new(Guid.NewGuid(), "pay", 100m, "UAH", "ok"), ct);
        var request = new CreateRefundProviderRequest(Guid.NewGuid(), "a", paid.ProviderPaymentId!, 100m, "UAH");
        var other = request with { OperationId = Guid.NewGuid(), RefundIdempotencyKey = "b" };
        var results = await Task.WhenAll(Adapter.CreateRefundAsync(request, ct), Adapter.CreateRefundAsync(other, ct));
        results.Select(x => x.Status).Should().BeEquivalentTo(new[] { PaymentProviderStatus.Succeeded, PaymentProviderStatus.Conflict });
        int winner = results[0].Status == PaymentProviderStatus.Succeeded ? 0 : 1;
        (await Adapter.CreateRefundAsync(winner == 0 ? request : other, ct)).Should().Be(results[winner]);
    }

    [Fact]
    public async Task ProviderContract_Sync_Success_And_Idempotent_Replay_And_Conflict_Isolation()
    {
        var ct = TestContext.Current.CancellationToken;
        var attemptId = Guid.NewGuid();
        var key = $"pay-{Guid.NewGuid():N}";

        var first = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attemptId, key, 250.50m, "UAH", "tok_ok"), ct);
        first.Status.Should().Be(PaymentProviderStatus.Succeeded);
        first.ProviderPaymentId.Should().NotBeNullOrWhiteSpace();
        first.Amount.Should().Be(250.50m);
        first.Currency.Should().Be("UAH");

        // Exact replay returns the same provider payment ID without double charge.
        var replay = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attemptId, key, 250.50m, "UAH", "tok_ok"), ct);
        replay.Should().BeEquivalentTo(first);

        // Changed amount or currency under the same key is isolated as Conflict.
        var amountConflict = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attemptId, key, 251.00m, "UAH", "tok_ok"), ct);
        amountConflict.Status.Should().Be(PaymentProviderStatus.Conflict);

        var currencyConflict = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(attemptId, key, 250.50m, "USD", "tok_ok"), ct);
        currencyConflict.Status.Should().Be(PaymentProviderStatus.Conflict);
    }

    [Fact]
    public async Task ProviderContract_Zero_Amount_Does_Not_Charge_And_Absent_Lookup_Never_Charges()
    {
        var ct = TestContext.Current.CancellationToken;
        var zeroKey = $"pay-zero-{Guid.NewGuid():N}";
        var zero = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), zeroKey, 0m, "UAH", "tok_ok"), ct);
        zero.Status.Should().Be(PaymentProviderStatus.Declined);
        zero.ProviderPaymentId.Should().BeNull();

        var missingKey = $"pay-missing-{Guid.NewGuid():N}";
        var lookup = await Adapter.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), missingKey, null, 100m, "UAH"), ct);
        lookup.Status.Should().Be(PaymentProviderStatus.Unknown);
        lookup.ProviderPaymentId.Should().BeNull();
    }

    [Fact]
    public async Task ProviderContract_RequiresAction_And_DelayedPending_Resolve_Via_Lookup()
    {
        var ct = TestContext.Current.CancellationToken;
        var actionKey = $"pay-3ds-{Guid.NewGuid():N}";
        await ScriptBehaviorAsync(actionKey, MockPaymentBehavior.RequiresAction);
        var created = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), actionKey, 400m, "UAH", "tok_3ds", "https://cinema.test/return"), ct);
        created.Status.Should().Be(PaymentProviderStatus.RequiresAction);
        created.ActionUrl.Should().NotBeNullOrWhiteSpace();

        // Client return alone does not confirm payment; status stays RequiresAction until provider completes.
        var beforeCompletion = await Adapter.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), actionKey, created.ProviderPaymentId, 400m, "UAH"), ct);
        beforeCompletion.Status.Should().Be(PaymentProviderStatus.RequiresAction);

        await CompleteRequiresActionAsync(actionKey, approved: true);
        var afterCompletion = await Adapter.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), actionKey, created.ProviderPaymentId, 400m, "UAH"), ct);
        afterCompletion.Status.Should().Be(PaymentProviderStatus.Succeeded);

        var delayedKey = $"pay-delayed-{Guid.NewGuid():N}";
        await ScriptBehaviorAsync(delayedKey, MockPaymentBehavior.DelayedSuccess);
        var pending = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), delayedKey, 300m, "UAH", "tok_pending"), ct);
        pending.Status.Should().Be(PaymentProviderStatus.Pending);

        var resolved = await Adapter.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), delayedKey, pending.ProviderPaymentId, 300m, "UAH"), ct);
        resolved.Status.Should().Be(PaymentProviderStatus.Succeeded);
    }

    [Fact]
    public async Task ProviderContract_TimeoutAfterCommit_And_Outage_And_Restart_Persistence()
    {
        var ct = TestContext.Current.CancellationToken;
        var successKey = $"pay-tos-{Guid.NewGuid():N}";
        var declineKey = $"pay-tod-{Guid.NewGuid():N}";
        await ScriptBehaviorAsync(successKey, MockPaymentBehavior.TimeoutAfterSuccess);
        await ScriptBehaviorAsync(declineKey, MockPaymentBehavior.TimeoutAfterDecline);

        Func<Task> lostSuccess = () => Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), successKey, 180m, "UAH", "tok_ok"), ct);
        await lostSuccess.Should().ThrowAsync<TimeoutException>();

        Func<Task> lostDecline = () => Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), declineKey, 180m, "UAH", "tok_ok"), ct);
        await lostDecline.Should().ThrowAsync<TimeoutException>();

        // Outage returns Unknown without mutating committed decisions.
        await SetOutageAsync(true);
        (await Adapter.GetPaymentStatusAsync(new GetPaymentStatusRequest(Guid.NewGuid(), successKey, null, 180m, "UAH"), ct))
            .Status.Should().Be(PaymentProviderStatus.Unknown);
        await SetOutageAsync(false);

        // Simulate full CinemaPlatform restart with a fresh adapter instance.
        var restarted = RecreateAdapterAfterRestart();
        var recoveredSuccess = await restarted.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), successKey, null, 180m, "UAH"), ct);
        recoveredSuccess.Status.Should().Be(PaymentProviderStatus.Succeeded);
        recoveredSuccess.ProviderPaymentId.Should().NotBeNullOrWhiteSpace();

        var recoveredDecline = await restarted.GetPaymentStatusAsync(
            new GetPaymentStatusRequest(Guid.NewGuid(), declineKey, null, 180m, "UAH"), ct);
        recoveredDecline.Status.Should().Be(PaymentProviderStatus.Declined);

        // Refund with separate idempotency key + timeout after commit -> lookup recovers Succeeded with 1 refund.
        var refundKey = $"ref-{Guid.NewGuid():N}";
        await ScriptBehaviorAsync(refundKey, MockPaymentBehavior.RefundTimeoutAfterSuccess);
        Func<Task> lostRefund = () => restarted.CreateRefundAsync(
            new CreateRefundProviderRequest(Guid.NewGuid(), refundKey, recoveredSuccess.ProviderPaymentId!, 180m, "UAH"), ct);
        await lostRefund.Should().ThrowAsync<TimeoutException>();

        var recoveredRefund = await restarted.GetRefundStatusAsync(
            new GetRefundStatusRequest(Guid.NewGuid(), refundKey, null, recoveredSuccess.ProviderPaymentId!, 180m, "UAH"), ct);
        recoveredRefund.Status.Should().Be(PaymentProviderStatus.Succeeded);
        recoveredRefund.ProviderRefundId.Should().NotBeNullOrWhiteSpace();

        var refundReplay = await restarted.CreateRefundAsync(
            new CreateRefundProviderRequest(Guid.NewGuid(), refundKey, recoveredSuccess.ProviderPaymentId!, 180m, "UAH"), ct);
        refundReplay.ProviderRefundId.Should().Be(recoveredRefund.ProviderRefundId);
    }

    [Fact]
    public async Task ProviderContract_Webhook_Verifies_Signature_And_Allows_Duplicate_Delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var webhookEvent = new NormalizedPaymentWebhookEvent(
            EventId: $"evt-{Guid.NewGuid():N}",
            OperationType: PaymentWebhookOperationType.Payment,
            IdempotencyKey: $"pay-{Guid.NewGuid():N}",
            ProviderReference: "mpay_1234567890",
            Status: PaymentProviderStatus.Succeeded,
            Amount: 350m,
            Currency: "UAH",
            OccurredAtUtc: DateTime.UtcNow);
        var rawBody = JsonSerializer.Serialize(webhookEvent, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var validSig = SignWebhook(rawBody);

        var invalid = await Adapter.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(rawBody, new Dictionary<string, string> { [MockPaymentProvider.SignatureHeader] = "tampered" }), ct);
        invalid.IsValid.Should().BeFalse();

        var missingSig = await Adapter.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(rawBody, new Dictionary<string, string>()), ct);
        missingSig.IsValid.Should().BeFalse();

        var first = await Adapter.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(rawBody, new Dictionary<string, string> { [MockPaymentProvider.SignatureHeader] = validSig }), ct);
        var duplicate = await Adapter.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(rawBody, new Dictionary<string, string> { [MockPaymentProvider.SignatureHeader] = validSig }), ct);
        first.IsValid.Should().BeTrue();
        duplicate.Should().BeEquivalentTo(first);
    }
}

public sealed class MockPaymentAdapterContractTests : PaymentAdapterContractTestsBase
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"cinema-mock-contract-{Guid.NewGuid():N}");
    private MockPaymentProvider _mock = null!;

    private MockPaymentProvider BuildProvider() => new(
        Options.Create(new PaymentProviderOptions
        {
            Provider = "Mock",
            MockStatePath = Path.Combine(_tempDir, "payments-state.json"),
            WebhookSecret = "contract-test-secret"
        }),
        NullLogger<MockPaymentProvider>.Instance);

    protected override IPaymentProviderAdapter CreateAdapter()
    {
        _mock = BuildProvider();
        return _mock;
    }

    protected override IPaymentProviderAdapter RecreateAdapterAfterRestart()
    {
        _mock = BuildProvider();
        return _mock;
    }

    protected override Task ScriptBehaviorAsync(string key, MockPaymentBehavior behavior)
        => _mock.ConfigureBehaviorAsync(key, behavior, TestContext.Current.CancellationToken);

    protected override Task CompleteRequiresActionAsync(string key, bool approved)
        => _mock.CompleteActionAsync(key, approved, TestContext.Current.CancellationToken);

    protected override Task SetOutageAsync(bool outage)
        => _mock.SetOutageAsync(outage, TestContext.Current.CancellationToken);

    protected override string SignWebhook(string rawBody) => _mock.SignWebhook(rawBody);

    protected override ValueTask CleanupAsync()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public void Production_Configuration_With_MockPaymentProvider_Blocks_Startup()
    {
        var prodOptions = new PaymentProviderOptions { Provider = "Mock", AllowMockInProduction = false };
        Action startProd = () => PaymentProviderGuard.EnsureAllowed(prodOptions, "Production");
        startProd.Should().Throw<InvalidOperationException>().WithMessage("*MockPaymentProvider*Production*");

        Action startDev = () => PaymentProviderGuard.EnsureAllowed(prodOptions, "Development");
        startDev.Should().NotThrow();

        var externalProd = new PaymentProviderOptions { Provider = "External", AllowMockInProduction = false };
        Action startExternalProd = () => PaymentProviderGuard.EnsureAllowed(externalProd, "Production");
        startExternalProd.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("test_fail_token")]
    [InlineData("test_requires_action_token")]
    [InlineData("test_pending_token")]
    [InlineData("test_timeout_after_success_token")]
    [InlineData("test_unavailable_token")]
    public async Task S8_Client_Checkout_Token_Cannot_Select_Payment_Outcome(string clientToken)
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await Adapter.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), $"pay-notoken-{Guid.NewGuid():N}", 200m, "UAH", clientToken), ct);

        // S8 #11: client-supplied token never triggers decline, 3DS, pending, timeout, or outage.
        result.Status.Should().Be(PaymentProviderStatus.Succeeded);
        result.ProviderPaymentId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task S8_Simulator_Supports_All_Decline_Codes_ManualReview_DuplicateWebhook_And_Standalone_ActionUrl()
    {
        var ct = TestContext.Current.CancellationToken;

        foreach (var declineCode in MockPaymentDeclineCodes.All)
        {
            var key = $"pay-decline-{declineCode}-{Guid.NewGuid():N}";
            await _mock.PrepareScenarioAsync(key, new MockScenarioConfig(MockPaymentBehavior.Decline, declineCode), ct);
            var declined = await _mock.CreatePaymentAsync(
                new CreatePaymentProviderRequest(Guid.NewGuid(), key, 150m, "UAH", "tok_opaque"), ct);
            declined.Status.Should().Be(PaymentProviderStatus.Declined);
            declined.ErrorCode.Should().Be(declineCode);
        }

        // ManualReview stays Unknown until explicitly resolved, and survives restart.
        var reviewKey = $"pay-review-{Guid.NewGuid():N}";
        await _mock.PrepareScenarioAsync(reviewKey, new MockScenarioConfig(MockPaymentBehavior.ManualReview, OrderReference: "ORD-REVIEW-1"), ct);
        var review = await _mock.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), reviewKey, 320m, "UAH", "tok_opaque"), ct);
        review.Status.Should().Be(PaymentProviderStatus.Unknown);
        review.ErrorCode.Should().Be("manual_review_required");

        var restarted = (MockPaymentProvider)RecreateAdapterAfterRestart();
        var resolved = await restarted.ResolvePaymentAsync(review.ProviderPaymentId!, approved: true, ct: ct);
        resolved.Should().NotBeNull();
        resolved!.Status.Should().Be(PaymentProviderStatus.Succeeded);

        // Re-resolving an already terminal payment is idempotent and cannot flip Succeeded to Declined.
        var flipAttempt = await restarted.ResolvePaymentAsync(review.ProviderPaymentId!, approved: false, MockPaymentDeclineCodes.PaymentCancelled, ct);
        flipAttempt!.Status.Should().Be(PaymentProviderStatus.Succeeded);

        // RequiresAction produces standalone /demo/payments/{providerId} URL and signed webhook replay works.
        var threeDsKey = $"pay-3ds-page-{Guid.NewGuid():N}";
        await restarted.PrepareScenarioAsync(threeDsKey, new MockScenarioConfig(MockPaymentBehavior.RequiresAction, OrderReference: "ORD-3DS-1"), ct);
        var threeDs = await restarted.CreatePaymentAsync(
            new CreatePaymentProviderRequest(Guid.NewGuid(), threeDsKey, 450m, "UAH", "tok_opaque"), ct);
        threeDs.Status.Should().Be(PaymentProviderStatus.RequiresAction);
        threeDs.ActionUrl.Should().Be($"/demo/payments/{threeDs.ProviderPaymentId}");

        await restarted.ResolvePaymentAsync(threeDs.ProviderPaymentId!, approved: true, ct: ct);
        var pkg = await restarted.BuildSignedWebhookAsync(threeDs.ProviderPaymentId!, "evt-dup-1", ct);
        pkg.Should().NotBeNull();
        var verified = await restarted.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(pkg!.RawBody, new Dictionary<string, string> { [MockPaymentProvider.SignatureHeader] = pkg.Signature }), ct);
        verified.IsValid.Should().BeTrue();
        verified.Event!.EventId.Should().Be("evt-dup-1");
        verified.Event.Status.Should().Be(PaymentProviderStatus.Succeeded);
    }
}
