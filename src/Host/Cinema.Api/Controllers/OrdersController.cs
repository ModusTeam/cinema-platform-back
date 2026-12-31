using Cinema.Application.Common.Interfaces;
using Cinema.Application.Orders.Commands.CancelOrder;
using Cinema.Application.Orders.Commands.CreateOrder;
using Cinema.Application.Orders.Commands.StartCheckout;
using Cinema.Application.Orders.Dtos;
using Cinema.Application.Orders.Queries.GetMyOrders;
using Cinema.Application.Orders.Queries.GetUserOrders;
using Cinema.Application.Orders.Queries.CalculateLoyaltyDiscountPreview;
using Cinema.Application.Orders.Queries.CalculateCheckoutPreview;
using Cinema.Application.Orders.Queries.GetOrderStatus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace Cinema.Api.Controllers;

[Authorize]
public class OrdersController : ApiController
{
    [Authorize(Roles = "User")]
    [ServiceFilter(typeof(Cinema.Api.Filters.ClientConfirmationFilter))]
    [HttpPost("reservations")]
    public async Task<IActionResult> Reserve([FromBody] ReserveOrderRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? requestId = null)
    {
        var result = await Mediator.Send(new ReserveOrderCommand(request.SessionId, request.SeatIds, requestId));
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [ServiceFilter(typeof(Cinema.Api.Filters.ClientConfirmationFilter))]
    [HttpPost("{id:guid}/checkout")]
    public async Task<IActionResult> StartCheckout(Guid id, [FromBody] StartCheckoutRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
    {
        var result = await Mediator.Send(new StartCheckoutCommand(
            id, request.PaymentToken, request.UseLoyaltyPoints, request.ApplyGoldUpgrade, request.QuoteId, idempotencyKey));
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [HttpPost("{id:guid}/cancel-uncertain-debit")]
    public async Task<IActionResult> CancelUncertainDebit(Guid id,
        [FromServices] IOrderCheckoutOrchestrator checkout, CancellationToken ct)
    {
        if (UserId == Guid.Empty) return Unauthorized();
        return HandleResult(await checkout.CancelUncertainDebitAsync(UserId, id, ct));
    }

    [HttpGet("{id:guid}/status")]
    public async Task<IActionResult> GetStatus(Guid id)
    {
        var result = await Mediator.Send(new GetOrderStatusQuery(id));
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [ServiceFilter(typeof(Cinema.Api.Filters.ClientConfirmationFilter))]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateOrderRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
    {
        var command = new CreateOrderCommand
        {
            SessionId = request.SessionId, 
            SeatIds = request.SeatIds, 
            PaymentToken = request.PaymentToken, 
            UseLoyaltyPoints = request.UseLoyaltyPoints,
            ApplyGoldUpgrade = request.ApplyGoldUpgrade,
            QuoteId = request.QuoteId,
            IdempotencyKey = idempotencyKey
        };
        
        var result = await Mediator.Send(command);
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [HttpPost("loyalty-discount-preview")]
    public async Task<IActionResult> PreviewLoyaltyDiscount([FromBody] LoyaltyDiscountPreviewRequest request)
    {
        var query = new CalculateLoyaltyDiscountPreviewQuery(request.SessionId, request.SeatIds);
        var result = await Mediator.Send(query);
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [HttpPost("checkout-preview")]
    public async Task<IActionResult> PreviewCheckout([FromBody] CheckoutPreviewRequest request)
    {
        var query = new CalculateCheckoutPreviewQuery(
            request.SessionId,
            request.SeatIds,
            request.UseLoyaltyPoints,
            request.ApplyGoldUpgrade,
            request.OrderId,
            request.RequestedLoyaltyPoints);

        var result = await Mediator.Send(query);
        return HandleResult(result);
    }

    [Authorize(Roles = "User")]
    [HttpGet]
    public async Task<ActionResult<OrderHistoryVm>> GetMyOrders(
        [FromQuery] int? limit = null,
        [FromQuery] int? skip = null,
        [FromQuery] string? cursor = null)
    {
        var result = await Mediator.Send(new GetMyOrdersQuery(limit, skip, cursor));
        return HandleResult(result);
    }
    
    [Authorize(Roles = "Admin,Manager,Support")]
    [HttpGet("user/{userId:guid}")]
    public async Task<IActionResult> GetOrdersByUserId(Guid userId)
    {
        var result = await Mediator.Send(new GetUserOrdersQuery(userId));
        return HandleResult(result);
    }
    
    [HttpPost("{id:guid}/cancel-reservation")]
    [Authorize(Roles = "User")]
    public async Task<IActionResult> CancelReservation(Guid id)
    {
        return HandleResult(await Mediator.Send(new CancelOrderCommand(id) { PendingOnly = true }));
    }

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = "Admin,Manager,Support,User")]
    public async Task<IActionResult> CancelMyOrder(Guid id)
    {
        var result = await Mediator.Send(new CancelOrderCommand(id));
        return HandleResult(result);
    }
}

public record CreateOrderRequest([property: JsonRequired] Guid SessionId, List<Guid> SeatIds, string PaymentToken, bool UseLoyaltyPoints = false, bool ApplyGoldUpgrade = false, Guid? QuoteId = null);
public record ReserveOrderRequest([property: JsonRequired] Guid SessionId, List<Guid> SeatIds);
public record StartCheckoutRequest(string PaymentToken, bool UseLoyaltyPoints = false, bool ApplyGoldUpgrade = false, Guid? QuoteId = null);
public record LoyaltyDiscountPreviewRequest([property: JsonRequired] Guid SessionId, List<Guid> SeatIds);
public record CheckoutPreviewRequest([property: JsonRequired] Guid SessionId, List<Guid> SeatIds, bool UseLoyaltyPoints = false, bool ApplyGoldUpgrade = false, Guid? OrderId = null, int? RequestedLoyaltyPoints = null);
