using Cinema.Application.Seats.Commands.BatchChangeSeatType;
using Cinema.Application.Seats.Commands.LockSeat;
using Cinema.Application.Seats.Commands.UnlockSeat;
using Cinema.Application.Seats.Commands.UpdateSeat;
using Cinema.Application.Seats.Commands.UpdateSeatStatus;
using Cinema.Application.Seats.Dtos;
using Cinema.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace Cinema.Api.Controllers;

public class SeatsController : ApiController
{
    [Authorize(Roles = "Admin,Manager")]
    [HttpPut("{id:guid}/type")]
    public async Task<IActionResult> ChangeType(Guid id, [FromBody] ChangeSeatTypeCommand command)
    {
        if (id != command.SeatId) return BadRequest("ID mismatch");
        return HandleResult(await Mediator.Send(command));
    }
    
    [Authorize(Roles = "Admin,Manager")]
    [HttpPut("batch-change-type")]
    public async Task<IActionResult> BatchChangeType([FromBody] BatchChangeSeatTypeCommand command)
    {
        return HandleResult(await Mediator.Send(command));
    }
    
    [HttpPost("lock")]
    [Authorize(Roles = "User")]
    public async Task<IActionResult> LockSeat([FromBody] LockSeatRequest request)
    {
        var command = new LockSeatCommand(request.SessionId, request.SeatId); 
        return HandleResult(await Mediator.Send(command));
    }

    [HttpPost("unlock")]
    [Authorize(Roles = "User")]
    public async Task<IActionResult> UnlockSeat([FromBody] LockSeatRequest request)
    {
        var command = new UnlockSeatCommand(request.SessionId, request.SeatId); 
        return HandleResult(await Mediator.Send(command));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] UpdateSeatStatusRequest request)
    {
        var command = new UpdateSeatStatusCommand(id, request.Status);
        var result = await Mediator.Send(command);
        return HandleResult(result);
    }
}

public record UpdateSeatStatusRequest([property: JsonRequired] SeatStatus Status);
