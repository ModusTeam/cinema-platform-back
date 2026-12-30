using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MediatR;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Cinema.Application.AdminLoyalty.Commands;
using Cinema.Application.AdminLoyalty.Queries;
using Cinema.Application.AdminLoyalty.GrantVipStatus;
using Cinema.Application.Common.Exceptions;

namespace Cinema.Api.Controllers.Admin
{
    [ApiController]
    [Route("api/admin/loyalty")]
    [Authorize(Roles = "Admin,Support")]
    public class AdminLoyaltyController : ControllerBase
    {
        private readonly ISender _mediator;

        public AdminLoyaltyController(ISender mediator)
        {
            _mediator = mediator;
        }

        [HttpGet("users/{userId}/balance")]
        public async Task<IActionResult> GetUserBalance(Guid userId)
        {
            var result = await _mediator.Send(new GetAdminUserBalanceQuery(userId));
            return Ok(result);
        }

        [HttpGet("users/{userId}/transactions")]
        public async Task<IActionResult> GetTransactionHistory(Guid userId, [FromQuery] int limit = 50, [FromQuery] int skip = 0)
        {
            var result = await _mediator.Send(new GetAdminTransactionHistoryQuery(userId, limit, skip));
            return Ok(result);
        }

        [Authorize(Roles = "Admin")]
        [ServiceFilter(typeof(Cinema.Api.Filters.ClientConfirmationFilter))]
        [HttpPost("modify-points")]
        public async Task<IActionResult> ModifyPoints(
            [FromBody] ModifyPointsRequestDto dto,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
        {
            var adminId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                          ?? User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(adminId))
                return Unauthorized();

            var command = new ModifyUserPointsCommand(dto.UserId, adminId, dto.Points, dto.Reason, idempotencyKey);
            try
            {
                var result = await _mediator.Send(command);
                return Ok(result);
            }
            catch (IdempotencyConflictException ex)
            {
                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = "Conflict",
                    Detail = ex.Message,
                    Instance = HttpContext.Request.Path
                };
                problem.Extensions["code"] = "AdminLoyalty.IdempotencyConflict";
                problem.Extensions["traceId"] = HttpContext.TraceIdentifier;
                return Conflict(problem);
            }
            catch (ArgumentException)
            {
                return BadRequest(new { code = "AdminLoyalty.InvalidAdjustment" });
            }
            catch (KeyNotFoundException)
            {
                return NotFound(new { code = "AdminLoyalty.ProfileNotFound" });
            }
        }

        [HttpGet("users")]
        public async Task<IActionResult> GetUsers([FromQuery] int limit = 50, [FromQuery] int skip = 0, [FromQuery] string? tier = null, [FromQuery] string? emailSearch = null)
        {
            var query = new GetAdminUsersQuery(limit, skip, tier, emailSearch);
            var result = await _mediator.Send(query);
            return Ok(result);
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("users/{userId}/vip")]
        public async Task<IActionResult> GrantVipStatus(Guid userId, [FromBody] GrantVipRequestDto dto)
        {
            var adminId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(adminId))
                return Unauthorized();
            var command = new GrantVipStatusCommand(userId, adminId, dto.Reason);
            
            try 
            {
                var result = await _mediator.Send(command);
                return Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message }); 
            }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("gold-compensations")]
        public async Task<IActionResult> CompensateGoldLoss(
            [FromBody] CompensateGoldLossRequestDto dto,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
        {
            var adminId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                          ?? User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(adminId))
                return Unauthorized();

            if (!string.IsNullOrWhiteSpace(dto.CompensationId) && !string.IsNullOrWhiteSpace(idempotencyKey)
                && !string.Equals(dto.CompensationId.Trim(), idempotencyKey.Trim(), StringComparison.Ordinal))
                return BadRequest(new { code = "AdminLoyalty.CompensationIdMismatch" });

            var compensationId = !string.IsNullOrWhiteSpace(dto.CompensationId)
                ? dto.CompensationId
                : idempotencyKey;
            if (string.IsNullOrWhiteSpace(compensationId))
                return BadRequest(new { code = "AdminLoyalty.CompensationIdRequired", message = "CompensationId or Idempotency-Key header is required." });

            try
            {
                var result = await _mediator.Send(new CompensateGoldLossCommand(
                    compensationId, dto.UserId, dto.OrderId, adminId, dto.Points, dto.Reason));
                return Ok(result);
            }
            catch (IdempotencyConflictException ex)
            {
                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = "Conflict",
                    Detail = ex.Message,
                    Instance = HttpContext.Request.Path
                };
                problem.Extensions["code"] = "AdminLoyalty.CompensationConflict";
                problem.Extensions["traceId"] = HttpContext.TraceIdentifier;
                return Conflict(problem);
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { code = "Order.NotFound", message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { code = "AdminLoyalty.GoldLossNotProven", message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { code = "AdminLoyalty.InvalidCompensation", message = ex.Message });
            }
        }
    }
    public record GrantVipRequestDto(string Reason);
    public record ModifyPointsRequestDto([property: JsonRequired] Guid UserId, [property: JsonRequired] int Points, string Reason);
    public record CompensateGoldLossRequestDto(
        [property: JsonRequired] Guid UserId,
        [property: JsonRequired] Guid OrderId,
        [property: JsonRequired] int Points,
        string Reason,
        string? CompensationId = null);
}
