using Cinema.Api.DTOs.Movies;
using Cinema.Domain.Entities;
using Mapster;

namespace Cinema.Api.Mappings;

public class MovieMappingConfig : IRegister
{
    public void Register(TypeAdapterConfig config)
    {
        config.NewConfig<Genre, string>()
            .MapWith(src => src.Name);

        config.NewConfig<Movie, MovieDto>()
            .Map(dest => dest.Id,           src => src.Id.Value)
            .Map(dest => dest.Status,       src => (int)src.Status)
            .Map(dest => dest.AgeRestriction, src => src.AgeRestriction)
            .Map(dest => dest.PosterUrl,    src => src.PosterUrl)
            .Map(dest => dest.BackdropUrl,  src => src.BackdropUrl)
            .Map(dest => dest.TrailerUrl,   src => src.TrailerUrl)
            .Map(dest => dest.Genres,       src => src.MovieGenres != null 
                ? src.MovieGenres.Where(mg => mg.Genre != null).Select(mg => mg.Genre!.Name).ToList() 
                : new List<string>())
            .Map(dest => dest.Cast,         src => src.Cast)
            .Map(dest => dest.GenreIds,     src => src.MovieGenres.Select(mg => mg.GenreId.Value).ToList())
            .Map(dest => dest.OriginalTitle, src => src.OriginalTitle)
            .Map(dest => dest.OriginalLanguageId, src => src.OriginalLanguageId.HasValue ? src.OriginalLanguageId.Value.Value : (Guid?)null)
            .Map(dest => dest.OriginalLanguageCode, src => src.OriginalLanguage != null ? src.OriginalLanguage.Code : null)
            .Map(dest => dest.CountryIds,   src => src.MovieCountries.Select(mc => mc.CountryId.Value).ToList())
            .Map(dest => dest.Countries,    src => src.MovieCountries != null
                ? src.MovieCountries.Where(mc => mc.Country != null).Select(mc => mc.Country!.Code).ToList()
                : new List<string>());

        config.NewConfig<Movie, MovieListDto>()
            .Map(dest => dest.Id,             src => src.Id.Value)
            .Map(dest => dest.Status,         src => (int)src.Status)
            .Map(dest => dest.PosterUrl,      src => src.PosterUrl)
            .Map(dest => dest.BackdropUrl,    src => src.BackdropUrl)
            .Map(dest => dest.Genres,         src => src.MovieGenres != null 
                ? src.MovieGenres.Where(mg => mg.Genre != null).Select(mg => mg.Genre!.Name).ToList() 
                : new List<string>())
            .Map(dest => dest.AgeRestriction, src => src.AgeRestriction)
            .Map(dest => dest.OriginalTitle,  src => src.OriginalTitle)
            .Map(dest => dest.OriginalLanguageCode, src => src.OriginalLanguage != null ? src.OriginalLanguage.Code : null)
            .Map(dest => dest.Countries,      src => src.MovieCountries != null
                ? src.MovieCountries.Where(mc => mc.Country != null).Select(mc => mc.Country!.Code).ToList()
                : new List<string>());

        config.NewConfig<MovieCastMember, ActorDto>()
            .Map(dest => dest.Name,     src => src.Name)
            .Map(dest => dest.Role,     src => src.Role)
            .Map(dest => dest.PhotoUrl, src => src.PhotoUrl);
    }
}
