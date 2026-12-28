using Cinema.Application.Cinemas.Dtos;
using Cinema.Application.Common.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Cinemas.Queries.GetCinemas;

public record GetCinemasQuery(bool? IsActive = true) : IRequest<List<CinemaDto>>;

public class GetCinemasQueryHandler(IApplicationDbContext context)
    : IRequestHandler<GetCinemasQuery, List<CinemaDto>>
{
    public async Task<List<CinemaDto>> Handle(GetCinemasQuery request, CancellationToken ct)
    {
        var query = context.Cinemas.AsNoTracking();
        if (request.IsActive.HasValue)
            query = query.Where(c => c.IsActive == request.IsActive.Value);

        return await query
            .OrderBy(c => c.City)
            .ThenBy(c => c.Name)
            .Select(c => new CinemaDto(c.Id.Value, c.Name, c.City, c.Address, c.TimeZone, c.IsActive))
            .ToListAsync(ct);
    }
}
