using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Errors;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Catalog.Application.Movies.Queries.GetMovieById;

public record GetMovieByIdQuery(Guid Id) : IRequest<Result<Movie>>;

public class GetMovieByIdQueryHandler(IApplicationDbContext context) 
    : IRequestHandler<GetMovieByIdQuery, Result<Movie>>
{
    public async Task<Result<Movie>> Handle(GetMovieByIdQuery request, CancellationToken ct)
    {
        var movieId = new EntityId<Movie>(request.Id);

        var movie = await context.Movies
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.MovieGenres)
                .ThenInclude(mg => mg.Genre)
            .Include(m => m.MovieCountries)
                .ThenInclude(mc => mc.Country)
            .Include(m => m.OriginalLanguage)
            .FirstOrDefaultAsync(m => m.Id == movieId, ct);
        if (movie == null)
            return Result.Failure<Movie>(MovieErrors.NotFound);

        return Result.Success(movie);
    }
}