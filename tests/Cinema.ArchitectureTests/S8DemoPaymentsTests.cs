using System.Reflection;
using Cinema.Api.Controllers;
using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cinema.ArchitectureTests;

public class S8DemoPaymentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Production_environment_blocks_all_demo_simulator_controls_and_redirect_pages_with_404()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s8-prod-block-{Guid.NewGuid():N}");
        try
        {
            var simulator = CreateSimulator(tempDir);
            var checkout = new RecordingCheckoutOrchestrator();
            var controller = new DemoPaymentsController(
                new StubHostEnvironment(Environments.Production),
                Options.Create(new PaymentProviderOptions { Provider = "Mock" }),
                simulator,
                checkout);

            Assert.IsType<NotFoundResult>(await controller.List(Ct));
            Assert.IsType<NotFoundResult>(await controller.Prepare(new("Decline"), Ct));
            Assert.IsType<NotFoundResult>(await controller.Resolve(new("mpay_1", true), Ct));
            Assert.IsType<NotFoundResult>(await controller.SimulateOutage(Ct));
            Assert.IsType<NotFoundResult>(await controller.Restore(Ct));
            Assert.IsType<NotFoundResult>(await controller.ReplayWebhook(new("mpay_1"), Ct));
            Assert.IsType<NotFoundResult>(await controller.RedirectPage("mpay_1", Ct));
            Assert.IsType<NotFoundResult>(await controller.ThreeDsPage("mpay_1", Ct));
            Assert.IsType<NotFoundResult>(await controller.SubmitDecision("mpay_1", "approve", Ct));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Demo_redirect_and_3ds_pages_display_demo_banner_without_real_card_inputs_and_settle_idempotently()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"s8-demo-ui-{Guid.NewGuid():N}");
        try
        {
            var simulator = CreateSimulator(tempDir);
            var checkout = new RecordingCheckoutOrchestrator();
            var controller = new DemoPaymentsController(
                new StubHostEnvironment(Environments.Development),
                Options.Create(new PaymentProviderOptions { Provider = "Mock" }),
                simulator,
                checkout);

            var key = $"pay-demo-ui-{Guid.NewGuid():N}";
            await simulator.PrepareScenarioAsync(
                key,
                new MockScenarioConfig(MockPaymentBehavior.RequiresAction, OrderReference: "ORD-DEMO-42", ReturnUrl: "/orders/ORD-DEMO-42"),
                Ct);

            var created = await simulator.CreatePaymentAsync(
                new CreatePaymentProviderRequest(Guid.NewGuid(), key, 930m, "UAH", "opaque-token"), Ct);
            Assert.Equal(PaymentProviderStatus.RequiresAction, created.Status);
            var paymentId = created.ProviderPaymentId!;

            // Redirect screen checks (S8 #12-14)
            var redirectResult = Assert.IsType<ContentResult>(await controller.RedirectPage(paymentId, Ct));
            Assert.Contains("text/html", redirectResult.ContentType);
            AssertDemoHtmlSafe(redirectResult.Content!, "ORD-DEMO-42", "930.00", "UAH");
            Assert.Contains($"/demo/payments/{paymentId}/3ds", redirectResult.Content!);

            // 3D Secure screen checks (S8 #13-14)
            var threeDsResult = Assert.IsType<ContentResult>(await controller.ThreeDsPage(paymentId, Ct));
            AssertDemoHtmlSafe(threeDsResult.Content!, "ORD-DEMO-42", "930.00", "UAH");
            Assert.Contains("AUTHENTICATION_FAILED", threeDsResult.Content!);
            Assert.Contains("PAYMENT_CANCELLED", threeDsResult.Content!);

            // Customer approves 3DS -> status transitions to Succeeded and webhook reconciliation is invoked via D2
            var decisionResult = Assert.IsType<ContentResult>(await controller.SubmitDecision(paymentId, "approve", Ct));
            Assert.Contains("DEMO MODE", decisionResult.Content!);
            Assert.Contains("Succeeded", decisionResult.Content!);
            var evt = Assert.Single(checkout.ReconciledWebhooks);
            Assert.Equal(paymentId, evt.ProviderReference);
            Assert.Equal(PaymentProviderStatus.Succeeded, evt.Status);
            Assert.Equal(930m, evt.Amount);
            Assert.Equal("UAH", evt.Currency);

            // Refreshing / re-posting Cancel after Succeeded cannot flip the finalized outcome
            var refreshCancel = Assert.IsType<ContentResult>(await controller.SubmitDecision(paymentId, "cancel", Ct));
            Assert.Contains("Succeeded", refreshCancel.Content!);
            var view = await simulator.GetPaymentViewAsync(paymentId, Ct);
            Assert.Equal(PaymentProviderStatus.Succeeded, view!.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Demo_control_endpoints_require_Admin_role()
    {
        var controlActions = new[]
        {
            nameof(DemoPaymentsController.List),
            nameof(DemoPaymentsController.Prepare),
            nameof(DemoPaymentsController.Resolve),
            nameof(DemoPaymentsController.SimulateOutage),
            nameof(DemoPaymentsController.Restore),
            nameof(DemoPaymentsController.ReplayWebhook)
        };

        foreach (var action in controlActions)
        {
            var method = typeof(DemoPaymentsController).GetMethod(action);
            Assert.NotNull(method);
            var auth = method!.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(auth);
            Assert.Equal("Admin", auth!.Roles);
        }
    }

    private static void AssertDemoHtmlSafe(string html, string orderRef, string amount, string currency)
    {
        Assert.Contains("DEMO MODE — NO REAL CHARGE", html);
        Assert.Contains("ДЕМО-РЕЖИМ — БЕЗ РЕАЛЬНОГО СПИСАННЯ", html);
        Assert.Contains(orderRef, html);
        Assert.Contains(amount, html);
        Assert.Contains(currency, html);
        Assert.Contains("Demo Card", html);
        Assert.DoesNotContain("type=\"password\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name=\"cvv\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name=\"cardNumber\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("name=\"sms\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("type=\"text\"", html, StringComparison.OrdinalIgnoreCase);
    }

    private static MockPaymentProvider CreateSimulator(string tempDir) => new(
        Options.Create(new PaymentProviderOptions
        {
            Provider = "Mock",
            MockStatePath = Path.Combine(tempDir, "state.json"),
            WebhookSecret = "s8-demo-secret"
        }),
        NullLogger<MockPaymentProvider>.Instance);

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Cinema.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class RecordingCheckoutOrchestrator : IOrderCheckoutOrchestrator
    {
        public List<NormalizedPaymentWebhookEvent> ReconciledWebhooks { get; } = [];

        public Task<Result<Guid>> ProcessCheckoutAsync(Guid userId, Guid orderId, bool applyGoldUpgrade, bool useLoyaltyPoints, string paymentToken, CancellationToken ct, Guid? quoteId = null, string? idempotencyKey = null)
            => throw new NotImplementedException();

        public Task<Result<Guid>> ProcessCheckoutAsync(Guid userId, Guid sessionId, List<Guid> seatIds, Guid orderId, bool applyGoldUpgrade, bool useLoyaltyPoints, string paymentToken, CancellationToken ct, Guid? quoteId = null, string? idempotencyKey = null)
            => throw new NotImplementedException();

        public Task<Result<Guid>> CancelUncertainDebitAsync(Guid userId, Guid orderId, CancellationToken ct)
            => throw new NotImplementedException();

        public Task RecoverGoldCheckoutsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RecoverPendingPaymentsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RecoverPendingCompensationsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RecoverTechnicalRefundsAsync(CancellationToken ct) => Task.CompletedTask;

        public Task ReconcileWebhookAsync(NormalizedPaymentWebhookEvent notification, CancellationToken ct)
        {
            ReconciledWebhooks.Add(notification);
            return Task.CompletedTask;
        }
    }
}
