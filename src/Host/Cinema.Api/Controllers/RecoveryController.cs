using System.Text;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cinema.Api.Controllers;

[ApiController]
public sealed class RecoveryController : ControllerBase
{
    [Authorize(Roles = "Admin")]
    [HttpPost("api/admin/notifications/{id:guid}/replay")]
    public async Task<IActionResult> Replay(Guid id, [FromServices] INotificationDeliveryService deliveries, CancellationToken ct)
    {
        if (User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier) is null && User.FindFirst("sub") is null)
            return Unauthorized();
        return await deliveries.ManualReplayAsync(id, ct) ? Ok() : Conflict();
    }

    [AllowAnonymous]
    [RequestSizeLimit(65536)]
    [HttpPost("api/payments/webhook")]
    public async Task<IActionResult> Webhook([FromServices] IPaymentProviderAdapter provider,
        [FromServices] IOrderCheckoutOrchestrator checkout, CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var body = await reader.ReadToEndAsync(ct);
        var headers = Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var verified = await provider.VerifyAndParseWebhookAsync(new PaymentWebhookPayload(body, headers), ct);
        if (!verified.IsValid || verified.Event is null) return Unauthorized();

        // A signed event is a hint. Only a provider lookup can change the financial state.
        await checkout.ReconcileWebhookAsync(verified.Event, ct);
        return Accepted();
    }
}
