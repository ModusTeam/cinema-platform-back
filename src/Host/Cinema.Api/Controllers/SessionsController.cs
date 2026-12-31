using System.Text.Json.Serialization;
using Cinema.Application.Sessions.Commands.CancelSession;
using Cinema.Application.Sessions.Commands.CreateSession;
using Cinema.Application.Sessions.Commands.Lifecycle;
using Cinema.Application.Sessions.Commands.RescheduleSession;
using Cinema.Application.Sessions.Dtos;
using Cinema.Application.Sessions.Queries.GetSessionById;
using Cinema.Application.Sessions.Queries.GetSessionsByDateQuery;
using Cinema.Application.Sessions.Queries.GetSessionSeats;
using Cinema.Application.Sessions.Queries.GetSessionsWithPaginationQuery;
using Cinema.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Cinema.Api.Modules;

namespace Cinema.Api.Controllers;

public class SessionsController : ApiController
{
    [HttpGet]
    public async Task<ActionResult<PaginatedList<SessionDto>>> GetAll([FromQuery] GetSessionsWithPaginationQuery query)
    {
        return HandleResult(await Mediator.Send(query));
    }
    
    [HttpGet("by-date")]
    public async Task<ActionResult<List<SessionDto>>> GetByDate([FromQuery] DateTime? date)
    {
        return HandleResult(await Mediator.Send(new GetSessionsByDateQuery(date)));
    }
    
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<SessionDto>> GetById(Guid id)
    {
        return HandleResult(await Mediator.Send(new GetSessionByIdQuery(id)));
    }
    
    [Authorize(Roles = "Admin,Manager")]
    [HttpPost]
    public async Task<IActionResult> Create(CreateSessionCommand command)
    {
        var result = await Mediator.Send(command);

        if (result.IsFailure) return HandleResult(result);

        return CreatedAtAction(nameof(GetById), new { id = result.Value }, result.Value);
    }
    
    [Authorize(Roles = "Admin,Manager")]
    [HttpPut("{id:guid}/reschedule")]
    public async Task<IActionResult> Reschedule(Guid id, [FromBody] RescheduleSessionCommand command)
    {
        if (id != command.SessionId) return BadRequest("Session ID mismatch");
        return HandleResult(await Mediator.Send(command));
    }
    
    [Authorize(Roles = "Admin,Manager")]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Cancel(Guid id)
    {
        return HandleResult(await Mediator.Send(new CancelSessionCommand(id)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:guid}/start")]
    public async Task<IActionResult> Start(Guid id)
    {
        return HandleResult(await Mediator.Send(new StartSessionCommand(id)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:guid}/interrupt")]
    public async Task<IActionResult> Interrupt(Guid id, [FromBody] InterruptSessionRequest request)
    {
        return HandleResult(await Mediator.Send(new InterruptSessionCommand(id, request.Reason)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:guid}/resume")]
    public async Task<IActionResult> Resume(Guid id, [FromBody] ResumeSessionRequest request)
    {
        return HandleResult(await Mediator.Send(new ResumeSessionCommand(id, request.DelayMinutes, request.Note)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:guid}/cancel-emergency")]
    public async Task<IActionResult> CancelEmergency(Guid id, [FromBody] CancelEmergencySessionRequest? request = null)
    {
        return HandleResult(await Mediator.Send(new FinalizeInterruptedSessionCommand(id, request?.Reason)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:guid}/cancel-cinema")]
    public async Task<IActionResult> CancelByCinema(Guid id, [FromBody] CancelEmergencySessionRequest request)
    {
        return HandleResult(await Mediator.Send(new CancelSessionWithBulkRefundCommand(
            id, string.IsNullOrWhiteSpace(request.Reason) ? "Cinema-initiated session cancellation" : request.Reason!)));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPut("{id:guid}/sales-window")]
    public async Task<IActionResult> UpdateSalesWindow(Guid id, [FromBody] UpdateSalesWindowRequest request)
    {
        return HandleResult(await Mediator.Send(new UpdateSessionSalesWindowCommand(id, request.SalesOpenAtUtc)));
    }
    
    [HttpGet("{id}/seats")]
    [OutputCache(PolicyName = DependencyInjection.SeatAvailabilityCachePolicy)]
    [ProducesResponseType(typeof(SessionSeatsVm), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSeats(Guid id)
    {
        var result = await Mediator.Send(new GetSessionSeatsQuery(id));
        return HandleResult(result);
    }
}

public sealed record InterruptSessionRequest(string Reason);
public sealed record ResumeSessionRequest([property: JsonRequired] int DelayMinutes, string? Note = null);
public sealed record CancelEmergencySessionRequest(string? Reason = null);
public sealed record UpdateSalesWindowRequest([property: JsonRequired] DateTime SalesOpenAtUtc);