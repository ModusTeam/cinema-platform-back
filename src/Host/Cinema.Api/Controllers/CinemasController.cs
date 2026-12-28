using Cinema.Application.Cinemas.Commands.CreateCinema;
using Cinema.Application.Cinemas.Queries.GetCinemas;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cinema.Api.Controllers;

public class CinemasController : ApiController
{
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] bool? isActive = true, CancellationToken ct = default)
    {
        return Ok(await Mediator.Send(new GetCinemasQuery(isActive), ct));
    }

    [Authorize(Roles = "Admin")]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateCinemaCommand command, CancellationToken ct = default)
    {
        return HandleResult(await Mediator.Send(command, ct));
    }
}
