using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Application.Countries.Dtos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Catalog.Application.Countries.Queries.GetCountries;

public record GetCountriesQuery : IRequest<List<CountryDto>>;

public class GetCountriesQueryHandler(IApplicationDbContext context)
    : IRequestHandler<GetCountriesQuery, List<CountryDto>>
{
    public async Task<List<CountryDto>> Handle(GetCountriesQuery request, CancellationToken ct)
    {
        return await context.Countries
            .AsNoTracking()
            .OrderBy(c => c.Code)
            .Select(c => new CountryDto(c.Id.Value, c.Code, c.Name))
            .ToListAsync(ct);
    }
}
