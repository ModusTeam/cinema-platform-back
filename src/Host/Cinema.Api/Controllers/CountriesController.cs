using Cinema.Catalog.Application.Countries.Commands.CreateCountry;
using Cinema.Catalog.Application.Countries.Queries.GetCountries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cinema.Api.Controllers;

public class CountriesController : ApiController
{
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        return Ok(await Mediator.Send(new GetCountriesQuery(), ct));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateCountryCommand command, CancellationToken ct)
    {
        return HandleResult(await Mediator.Send(command, ct));
    }
}
