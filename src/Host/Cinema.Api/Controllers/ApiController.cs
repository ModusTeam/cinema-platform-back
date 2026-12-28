using System.Security.Claims;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Cinema.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public abstract class ApiController : ControllerBase
{
    private ISender? _sender;
    protected ISender Mediator => _sender ??= HttpContext.RequestServices.GetRequiredService<ISender>();
    
    protected Guid UserId
    {
        get
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value 
                               ?? User.FindFirst("sub")?.Value;
            return Guid.TryParse(userIdString, out var userId) ? userId : Guid.Empty;
        }
    }

    protected ActionResult HandleResult<T>(Result<T> result)
    {
        if (result.IsFailure) return HandleError(result.Error);
        return Ok(result.Value);
    }

    protected ActionResult HandleResult(Result result)
    {
        if (result.IsFailure) return HandleError(result.Error);
        return NoContent();
    }

    private ActionResult HandleError(Error error)
    {
        var statusCode = error.Code switch
        {
            "MovieImage.TooLarge" => StatusCodes.Status413PayloadTooLarge,
            "MovieImage.Unavailable" => StatusCodes.Status503ServiceUnavailable,
            "MovieImage.ProviderFailure" => StatusCodes.Status502BadGateway,
            "MovieImage.Timeout" => StatusCodes.Status504GatewayTimeout,
            "Order.IdempotencyConflict" => StatusCodes.Status409Conflict,
            "Order.QuoteChanged" => StatusCodes.Status409Conflict,
            "Order.GoldUpgradeFailed" => StatusCodes.Status409Conflict,
            "Order.GoldUpgradeDisallowed" => StatusCodes.Status409Conflict,
            "Seat.Locked" => StatusCodes.Status409Conflict,
            "Session.Busy" => StatusCodes.Status409Conflict,
            "Hall.LayoutLocked" => StatusCodes.Status409Conflict,
            "Hall.TechnologyInUseBySessions" => StatusCodes.Status409Conflict,
            "Hall.Inactive" => StatusCodes.Status409Conflict,
            "Country.DuplicateCode" => StatusCodes.Status409Conflict,
            "Language.DuplicateCode" => StatusCodes.Status409Conflict,
            "Cinema.Duplicate" => StatusCodes.Status409Conflict,
            "Pricing.Conflict" => StatusCodes.Status409Conflict,
            "Seat.AlreadyLocked" => StatusCodes.Status409Conflict,
            "Ticket.Expired" => StatusCodes.Status409Conflict,
            "User.DateOfBirthAlreadySet" => StatusCodes.Status409Conflict,
            "Auth.ForbiddenCinema" => StatusCodes.Status403Forbidden,
            "Auth.Forbidden" => StatusCodes.Status403Forbidden,
            "Loyalty.StaffAccountNoProfile" => StatusCodes.Status403Forbidden,
            var code when code.Contains("NotFound", StringComparison.OrdinalIgnoreCase) => StatusCodes.Status404NotFound,
            var code when code.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) => StatusCodes.Status401Unauthorized,
            _ => StatusCodes.Status400BadRequest
        };

        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = GetTitle(error),
            Detail = error.Description,
            Type = "https://tools.ietf.org/html/rfc7231#section-6.5.1",
            Instance = HttpContext.Request.Path
        };

        problemDetails.Extensions.Add("code", error.Code);
        problemDetails.Extensions.Add("traceId", HttpContext.TraceIdentifier);
        if (error.Metadata is not null)
        {
            var key = error.Code is "Order.QuoteChanged" or "Order.GoldUpgradeFailed" ? "quote" : "metadata";
            problemDetails.Extensions.Add(key, error.Metadata);
        }

        return StatusCode(statusCode, problemDetails);
    }

    private static string GetTitle(Error error) =>
        error.Code switch
        {
            "MovieImage.TooLarge" => "Payload Too Large",
            "MovieImage.Unavailable" => "Service Unavailable",
            "MovieImage.ProviderFailure" => "Image Storage Error",
            "MovieImage.Timeout" => "Image Storage Timeout",
            "Auth.ForbiddenCinema" => "Forbidden",
            "Auth.Forbidden" => "Forbidden",
            "Loyalty.StaffAccountNoProfile" => "Forbidden",
            var code when code.Contains("NotFound") => "Resource Not Found",
            var code when code.Contains("Validation") => "Validation Error",
            "Order.IdempotencyConflict" => "Conflict",
            "Order.QuoteChanged" => "Conflict",
            "Order.GoldUpgradeFailed" => "Conflict",
            "Order.GoldUpgradeDisallowed" => "Conflict",
            "Seat.Locked" => "Conflict",
            "Session.Busy" => "Conflict",
            "Hall.LayoutLocked" => "Conflict",
            "Hall.TechnologyInUseBySessions" => "Conflict",
            "Hall.Inactive" => "Conflict",
            "Country.DuplicateCode" => "Conflict",
            "Language.DuplicateCode" => "Conflict",
            "Cinema.Duplicate" => "Conflict",
            "Pricing.Conflict" => "Conflict",
            "Seat.AlreadyLocked" => "Conflict",
            "User.DateOfBirthAlreadySet" => "Conflict",
            _ => "Bad Request"
        };
}
