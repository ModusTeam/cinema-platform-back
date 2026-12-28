using Cinema.Domain.Common;

namespace Cinema.Catalog.Domain.Entities;

public class MovieCountry
{
    public EntityId<Movie> MovieId { get; private set; }
    public Movie? Movie { get; private set; }

    public EntityId<Country> CountryId { get; private set; }
    public Country? Country { get; private set; }

    private MovieCountry(EntityId<Movie> movieId, EntityId<Country> countryId)
    {
        MovieId = movieId;
        CountryId = countryId;
    }

    private MovieCountry(Movie movie, Country country)
    {
        MovieId = movie.Id;
        Movie = movie;
        CountryId = country.Id;
        Country = country;
    }

    public static MovieCountry New(EntityId<Movie> movieId, EntityId<Country> countryId)
        => new(movieId, countryId);

    public static MovieCountry Create(Movie movie, Country country)
        => new(movie, country);
}
