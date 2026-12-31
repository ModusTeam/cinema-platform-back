using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Application.Languages.Dtos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Catalog.Application.Languages.Queries.GetLanguages;

public record GetLanguagesQuery : IRequest<List<LanguageDto>>;

public class GetLanguagesQueryHandler(IApplicationDbContext context)
    : IRequestHandler<GetLanguagesQuery, List<LanguageDto>>
{
    public async Task<List<LanguageDto>> Handle(GetLanguagesQuery request, CancellationToken ct)
    {
        return await context.Languages
            .AsNoTracking()
            .OrderBy(l => l.Code)
            .Select(l => new LanguageDto(l.Id.Value, l.Code, l.Name))
            .ToListAsync(ct);
    }
}
