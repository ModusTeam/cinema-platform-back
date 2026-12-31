using Cinema.Catalog.Application.Languages.Commands.CreateLanguage;
using Cinema.Catalog.Application.Languages.Queries.GetLanguages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cinema.Api.Controllers;

public class LanguagesController : ApiController
{
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        return Ok(await Mediator.Send(new GetLanguagesQuery(), ct));
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateLanguageCommand command, CancellationToken ct)
    {
        return HandleResult(await Mediator.Send(command, ct));
    }
}
