using System.Text.Json.Serialization;
using System.Globalization;
using System.Net;
using Cinema.Application.Common.Interfaces;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Cinema.Api.Controllers;

/// <summary>
/// Standalone Demo Payment Redirect/3DS screens and simulator control endpoints (S8 / T040).
/// Strictly disabled (HTTP 404) in Production and whenever MockPaymentProvider is not active.
/// Never directly mutates Orders, Tickets, Profiles, or Balances — CinemaPlatform receives results only via D2.
/// </summary>
[ApiController]
[Route("demo/payments")]
public sealed class DemoPaymentsController(
    IHostEnvironment environment,
    IOptions<PaymentProviderOptions> paymentOptions,
    MockPaymentProvider simulator,
    IOrderCheckoutOrchestrator checkout) : ControllerBase
{
    private bool IsDemoSimulatorAvailable()
        => !environment.IsProduction() &&
           string.Equals(paymentOptions.Value.Provider, "Mock", StringComparison.OrdinalIgnoreCase);

    // -------------------------------------------------------------------------
    // Simulator Control Endpoints (S8 #10, #15 — Admin-only, non-Production)
    // -------------------------------------------------------------------------

    [Authorize(Roles = "Admin")]
    [HttpGet("control/list")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        return Ok(await simulator.ListSnapshotAsync(ct));
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("control/prepare")]
    public async Task<IActionResult> Prepare([FromBody] PrepareDemoPaymentRequest request, CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        if (!Enum.TryParse<MockPaymentBehavior>(request.Behavior.Replace("_", string.Empty), ignoreCase: true, out var behavior))
            return BadRequest(new { error = "Unknown simulator behavior.", allowed = Enum.GetNames<MockPaymentBehavior>() });

        var config = new MockScenarioConfig(
            behavior,
            request.DeclineReasonCode,
            request.OrderReference,
            request.SyntheticMethodLabel,
            request.ReturnUrl);

        if (string.IsNullOrWhiteSpace(request.TargetKey))
            await simulator.QueueNextPaymentScenarioAsync(config, ct);
        else
            await simulator.PrepareScenarioAsync(request.TargetKey.Trim(), config, ct);

        return Ok(new { prepared = true, targetKey = request.TargetKey ?? "<next>", behavior = behavior.ToString() });
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("control/resolve")]
    public async Task<IActionResult> Resolve([FromBody] ResolveDemoPaymentRequest request, CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        var updated = await simulator.ResolvePaymentAsync(request.PaymentIdOrKey, request.Approved, request.DeclineReasonCode, ct);
        if (updated is null) return NotFound();

        if (request.TriggerWebhook)
        {
            var webhook = await simulator.BuildSignedWebhookAsync(updated.ProviderPaymentId, ct: ct);
            if (webhook is not null)
                await checkout.ReconcileWebhookAsync(webhook.Event, ct);
        }

        return Ok(updated);
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("control/simulate-outage")]
    public async Task<IActionResult> SimulateOutage(CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        await simulator.SetOutageAsync(true, ct);
        return Ok(new { globalOutage = true });
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("control/restore")]
    public async Task<IActionResult> Restore(CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        await simulator.SetOutageAsync(false, ct);
        return Ok(new { globalOutage = false });
    }

    [Authorize(Roles = "Admin")]
    [HttpPost("control/replay-webhook")]
    public async Task<IActionResult> ReplayWebhook([FromBody] ReplayDemoWebhookRequest request, CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        var webhook = await simulator.BuildSignedWebhookAsync(request.PaymentIdOrKey, request.EventId, ct);
        if (webhook is null) return NotFound();

        var verified = await simulator.VerifyAndParseWebhookAsync(
            new PaymentWebhookPayload(
                webhook.RawBody,
                new Dictionary<string, string> { [MockPaymentProvider.SignatureHeader] = webhook.Signature }),
            ct);
        if (!verified.IsValid || verified.Event is null)
            return Unauthorized();

        await checkout.ReconcileWebhookAsync(verified.Event, ct);
        return Accepted(new { eventId = verified.Event.EventId, status = verified.Event.Status.ToString() });
    }

    // -------------------------------------------------------------------------
    // Standalone Demo Redirect & 3D Secure Pages (S8 #12–15 — non-Production)
    // -------------------------------------------------------------------------

    [AllowAnonymous]
    [HttpGet("{paymentId}")]
    public async Task<IActionResult> RedirectPage(string paymentId, CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        var payment = await simulator.GetPaymentViewAsync(paymentId, ct);
        if (payment is null) return NotFound();

        return Content(RenderRedirectHtml(payment), "text/html; charset=utf-8");
    }

    [AllowAnonymous]
    [HttpGet("{paymentId}/3ds")]
    public async Task<IActionResult> ThreeDsPage(string paymentId, CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();
        var payment = await simulator.GetPaymentViewAsync(paymentId, ct);
        if (payment is null) return NotFound();

        return Content(RenderThreeDsHtml(payment), "text/html; charset=utf-8");
    }

    [AllowAnonymous]
    [HttpPost("{paymentId}/decision")]
    public async Task<IActionResult> SubmitDecision(
        string paymentId,
        [FromForm] string decision,
        CancellationToken ct)
    {
        if (!IsDemoSimulatorAvailable()) return NotFound();

        var normalized = (decision ?? string.Empty).Trim().ToLowerInvariant();
        var (approved, declineCode) = normalized switch
        {
            "approve" => (true, (string?)null),
            "cancel" => (false, MockPaymentDeclineCodes.PaymentCancelled),
            "decline" => (false, MockPaymentDeclineCodes.AuthenticationFailed),
            _ => (false, MockPaymentDeclineCodes.PaymentRejected)
        };

        var updated = await simulator.ResolvePaymentAsync(paymentId, approved, declineCode, ct);
        if (updated is null) return NotFound();

        // Notify CinemaPlatform strictly through the verified D2 webhook/reconciliation boundary.
        var webhook = await simulator.BuildSignedWebhookAsync(updated.ProviderPaymentId, ct: ct);
        if (webhook is not null)
        {
            try
            {
                await checkout.ReconcileWebhookAsync(webhook.Event, ct);
            }
            catch
            {
                // Platform recovery/lookup resolves state independently if reconciliation is temporarily busy.
            }
        }

        return Content(RenderResultHtml(updated), "text/html; charset=utf-8");
    }

    private static string RenderRedirectHtml(MockPaymentRecordView p)
    {
        var id = WebUtility.HtmlEncode(p.ProviderPaymentId);
        var orderRef = WebUtility.HtmlEncode(p.OrderReference ?? p.AttemptId.ToString("D"));
        var amount = WebUtility.HtmlEncode(p.Amount.ToString("0.00", CultureInfo.InvariantCulture));
        var currency = WebUtility.HtmlEncode(p.Currency);
        var method = WebUtility.HtmlEncode(p.SyntheticMethodLabel);
        var status = WebUtility.HtmlEncode(p.Status.ToString());

        var actions = p.Status is PaymentProviderStatus.Pending or PaymentProviderStatus.RequiresAction
            ? $"""
               <div class="actions">
                 <a class="btn primary" href="/demo/payments/{id}/3ds">Continue to Demo 3D Secure</a>
                 <form method="post" action="/demo/payments/{id}/decision">
                   <input type="hidden" name="decision" value="approve" />
                   <button type="submit" class="btn success">Approve Demo Payment</button>
                 </form>
                 <form method="post" action="/demo/payments/{id}/decision">
                   <input type="hidden" name="decision" value="cancel" />
                   <button type="submit" class="btn danger">Cancel Payment</button>
                 </form>
               </div>
               """
            : $"""<p class="final">Payment already settled with status: <strong>{status}</strong>. Refreshing does not charge again.</p>""";

        return WrapPage("CinemaPlatform Demo Payment Simulator", $"""
            <h1>Demo Payment Confirmation</h1>
            <dl class="summary">
              <dt>Order / Attempt</dt><dd>{orderRef}</dd>
              <dt>Amount</dt><dd>{amount} {currency}</dd>
              <dt>Synthetic Method</dt><dd>{method}</dd>
              <dt>Status</dt><dd>{status}</dd>
            </dl>
            <p class="notice">No real card details, CVV, bank passwords, or SMS codes are collected on this simulator screen.</p>
            {actions}
            """);
    }

    private static string RenderThreeDsHtml(MockPaymentRecordView p)
    {
        var id = WebUtility.HtmlEncode(p.ProviderPaymentId);
        var orderRef = WebUtility.HtmlEncode(p.OrderReference ?? p.AttemptId.ToString("D"));
        var amount = WebUtility.HtmlEncode(p.Amount.ToString("0.00", CultureInfo.InvariantCulture));
        var currency = WebUtility.HtmlEncode(p.Currency);
        var method = WebUtility.HtmlEncode(p.SyntheticMethodLabel);
        var status = WebUtility.HtmlEncode(p.Status.ToString());

        var actions = p.Status is PaymentProviderStatus.Pending or PaymentProviderStatus.RequiresAction
            ? $"""
               <div class="actions">
                 <form method="post" action="/demo/payments/{id}/decision">
                   <input type="hidden" name="decision" value="approve" />
                   <button type="submit" class="btn success">Approve 3D Secure</button>
                 </form>
                 <form method="post" action="/demo/payments/{id}/decision">
                   <input type="hidden" name="decision" value="decline" />
                   <button type="submit" class="btn warn">Decline 3D Secure (AUTHENTICATION_FAILED)</button>
                 </form>
                 <form method="post" action="/demo/payments/{id}/decision">
                   <input type="hidden" name="decision" value="cancel" />
                   <button type="submit" class="btn danger">Cancel (PAYMENT_CANCELLED)</button>
                 </form>
               </div>
               """
            : $"""<p class="final">3D Secure step already finalized: <strong>{status}</strong>.</p>""";

        return WrapPage("CinemaPlatform Demo 3D Secure", $"""
            <h1>Simulated 3D Secure Verification</h1>
            <dl class="summary">
              <dt>Order / Attempt</dt><dd>{orderRef}</dd>
              <dt>Amount</dt><dd>{amount} {currency}</dd>
              <dt>Synthetic Method</dt><dd>{method}</dd>
              <dt>Status</dt><dd>{status}</dd>
            </dl>
            <p class="notice">Choose a deterministic test verification outcome below. No bank credentials or SMS codes are requested.</p>
            {actions}
            """);
    }

    private static string RenderResultHtml(MockPaymentRecordView p)
    {
        var orderRef = WebUtility.HtmlEncode(p.OrderReference ?? p.AttemptId.ToString("D"));
        var amount = WebUtility.HtmlEncode(p.Amount.ToString("0.00", CultureInfo.InvariantCulture));
        var currency = WebUtility.HtmlEncode(p.Currency);
        var status = WebUtility.HtmlEncode(p.Status.ToString());
        var code = string.IsNullOrWhiteSpace(p.ErrorCode) ? "" : $" ({WebUtility.HtmlEncode(p.ErrorCode)})";
        var safeReturn = !string.IsNullOrWhiteSpace(p.ReturnUrl) &&
            (p.ReturnUrl.StartsWith("/", StringComparison.Ordinal) || p.ReturnUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || p.ReturnUrl.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
            ? $"""<p><a class="btn primary" href="{WebUtility.HtmlEncode(p.ReturnUrl)}">Return to CinemaPlatform</a></p>"""
            : string.Empty;

        return WrapPage("Demo Payment Outcome", $"""
            <h1>Demo Payment Outcome: {status}{code}</h1>
            <dl class="summary">
              <dt>Order / Attempt</dt><dd>{orderRef}</dd>
              <dt>Amount</dt><dd>{amount} {currency}</dd>
              <dt>Provider Reference</dt><dd>{WebUtility.HtmlEncode(p.ProviderPaymentId)}</dd>
            </dl>
            <p class="notice">Final status is confirmed strictly through CinemaPlatform's server-side payment verification.</p>
            {safeReturn}
            """);
    }

    private static string WrapPage(string title, string body) => $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>{{WebUtility.HtmlEncode(title)}}</title>
          <style>
            body { font-family: system-ui, -apple-system, sans-serif; background: #f4f5f7; color: #1f2937; margin: 0; padding: 24px; }
            .banner { background: #fef3c7; border: 2px solid #d97706; color: #92400e; padding: 12px 16px; border-radius: 8px; font-weight: 700; text-align: center; margin-bottom: 20px; }
            .card { max-width: 560px; margin: 0 auto; background: #ffffff; border: 1px solid #d1d5db; border-radius: 12px; padding: 24px; box-shadow: 0 2px 8px rgba(0,0,0,0.06); }
            .summary { display: grid; grid-template-columns: 160px 1fr; gap: 8px 12px; margin: 16px 0; }
            .summary dt { font-weight: 600; color: #4b5563; }
            .summary dd { margin: 0; }
            .notice { font-size: 0.9rem; color: #4b5563; background: #f9fafb; padding: 10px 12px; border-radius: 6px; }
            .actions { display: flex; flex-wrap: wrap; gap: 10px; margin-top: 18px; }
            .btn { display: inline-block; padding: 10px 16px; border: 0; border-radius: 6px; font-weight: 600; cursor: pointer; text-decoration: none; font-size: 0.95rem; }
            .primary { background: #2563eb; color: #fff; }
            .success { background: #059669; color: #fff; }
            .warn { background: #d97706; color: #fff; }
            .danger { background: #dc2626; color: #fff; }
          </style>
        </head>
        <body>
          <div class="card">
            <div class="banner" role="alert">DEMO MODE — NO REAL CHARGE · ДЕМО-РЕЖИМ — БЕЗ РЕАЛЬНОГО СПИСАННЯ</div>
            {{body}}
          </div>
        </body>
        </html>
        """;
}

public sealed record PrepareDemoPaymentRequest(
    string Behavior,
    string? TargetKey = null,
    string? DeclineReasonCode = null,
    string? OrderReference = null,
    string? SyntheticMethodLabel = null,
    string? ReturnUrl = null);

public sealed record ResolveDemoPaymentRequest(
    string PaymentIdOrKey,
    [property: JsonRequired] bool Approved,
    string? DeclineReasonCode = null,
    bool TriggerWebhook = true);

public sealed record ReplayDemoWebhookRequest(
    string PaymentIdOrKey,
    string? EventId = null);
