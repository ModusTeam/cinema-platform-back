using Cinema.Api.Controllers;
using Cinema.Application.Common.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Cinema.Api.Filters;

public sealed class ClientConfirmationFilter(CheckoutPolicyOptions policy) : IActionFilter
{
    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (!policy.RequireClientConfirmation) return;

        var keys = context.HttpContext.Request.Headers["Idempotency-Key"];
        if (keys.Count != 1 || string.IsNullOrWhiteSpace(keys[0]))
        {
            context.Result = new BadRequestObjectResult(new { code = "Idempotency.KeyRequired" });
            return;
        }

        if (context.ActionArguments.Values.Any(argument => argument switch
        {
            CreateOrderRequest create => create.QuoteId.GetValueOrDefault() == Guid.Empty,
            StartCheckoutRequest start => start.QuoteId.GetValueOrDefault() == Guid.Empty,
            _ => false
        }))
            context.Result = new BadRequestObjectResult(new { code = "Order.QuoteIdRequired" });
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}
