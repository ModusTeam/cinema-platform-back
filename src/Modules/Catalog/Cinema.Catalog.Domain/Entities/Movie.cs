using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;
using Pgvector;

namespace Cinema.Catalog.Domain.Entities;

public class MovieCastMember
{
    public int? ExternalId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Role { get; set; }
    public string? PhotoUrl { get; set; }
}

public class Movie : BaseEntity
{
    public EntityId<Movie> Id { get; private set; }
    public int? ExternalId { get; private set; }
    public string Title { get; private set; } = null!;
    public string? OriginalTitle { get; private set; }
    public string? Description { get; private set; }
    public int DurationMinutes { get; private set; }
    public decimal Rating { get; private set; }
    public int ReleaseYear { get; private set; }
    
    public string? PosterUrl { get; private set; }
    public string? BackdropUrl { get; private set; }
    public string? PosterPublicId { get; private set; }
    public string? BackdropPublicId { get; private set; }
    public string? TrailerUrl { get; private set; }
    
    public MovieStatus Status { get; private set; } = MovieStatus.ComingSoon;
    public bool IsDeleted { get; private set; } = false;
    public string? AgeRestriction { get; private set; }
    
    public List<MovieCastMember> Cast { get; private set; } = [];

    /// <summary>
    /// Replaces the full cast list for manual entry or import/sync.
    /// </summary>
    public void SetCast(IEnumerable<MovieCastMember> cast)
    {
        Cast = cast.ToList();
    }

    public ICollection<MovieGenre> MovieGenres { get; private set; } = [];
    public ICollection<MovieCountry> MovieCountries { get; private set; } = [];
    public EntityId<Language>? OriginalLanguageId { get; private set; }
    public Language? OriginalLanguage { get; private set; }
    public Vector? Embedding { get; private set; }
    
    private Movie() { }

    public static Movie CreateManual(
        string title,
        string description,
        int durationMinutes,
        int releaseYear,
        MovieStatus status,
        decimal? rating = null,
        string? ageRestriction = null,
        string? trailerUrl = null,
        string? originalTitle = null,
        EntityId<Language>? originalLanguageId = null)
    {
        var movie = new Movie
        {
            Id = new EntityId<Movie>(Guid.NewGuid()),
            Title = title,
            OriginalTitle = string.IsNullOrWhiteSpace(originalTitle) ? null : originalTitle.Trim(),
            Description = description,
            DurationMinutes = durationMinutes,
            ReleaseYear = releaseYear,
            Status = status,
            ExternalId = null,
            Rating = rating ?? 0,
            AgeRestriction = ageRestriction,
            TrailerUrl = trailerUrl,
            OriginalLanguageId = originalLanguageId
        };

        return movie;
    }

    public static Movie CreateDeterministic(
        EntityId<Movie> id,
        int? externalId,
        string title,
        string? description,
        int durationMinutes,
        int releaseYear,
        MovieStatus status,
        decimal rating,
        string? ageRestriction,
        string? posterUrl,
        string? trailerUrl,
        string? originalTitle,
        EntityId<Language>? originalLanguageId)
    {
        return new Movie
        {
            Id = id,
            ExternalId = externalId,
            Title = title,
            OriginalTitle = string.IsNullOrWhiteSpace(originalTitle) ? null : originalTitle.Trim(),
            Description = description,
            DurationMinutes = durationMinutes,
            ReleaseYear = releaseYear,
            Status = status,
            Rating = rating,
            AgeRestriction = ageRestriction,
            PosterUrl = posterUrl,
            TrailerUrl = trailerUrl,
            OriginalLanguageId = originalLanguageId
        };
    }
    
    public void ChangeStatus(MovieStatus newStatus)
    {
        Status = newStatus;
    }
    
    public void Delete()
    {
        IsDeleted = true;
    }
    
    public void Restore()
    {
        IsDeleted = false;
    }
    
    public void ReplaceGenres(IEnumerable<Genre> genres)
    {
        List<Genre> selected = genres.ToList();
        foreach (MovieGenre association in MovieGenres.Where(link => selected.All(genre => genre.Id != link.GenreId)).ToList())
            MovieGenres.Remove(association);
        foreach (Genre genre in selected) AddGenre(genre);
    }

    public void ClearGenres()
    {
        MovieGenres.Clear();
    }

    private Movie(
        EntityId<Movie> id,
        int? externalId,
        string title,
        string? description,
        int durationMinutes,
        decimal rating,
        int releaseYear,
        string? posterUrl,
        string? backdropUrl,
        string? trailerUrl,
        string? ageRestriction)
    {
        Id = id;
        ExternalId = externalId;
        Title = title;
        Description = description;
        DurationMinutes = durationMinutes;
        Rating = rating;
        ReleaseYear = releaseYear;
        PosterUrl = posterUrl;
        BackdropUrl = backdropUrl;
        TrailerUrl = trailerUrl;
        AgeRestriction = ageRestriction;
    }

    public static Movie Import(
        int externalId,
        string title,
        string? description,
        int duration,
        decimal rating,
        DateTime? releaseDate,
        string? posterUrl,
        string? backdropUrl,
        string? trailerUrl,
        string? ageRestriction = null)
    {
        var movie = new Movie(
            EntityId<Movie>.New(),
            externalId,
            title,
            description,
            duration,
            rating,
            releaseDate?.Year ?? DateTime.UtcNow.Year,
            posterUrl,
            backdropUrl,
            trailerUrl,
            ageRestriction
        );

        return movie;
    }

    public void UpdateFromTmdb(
        string title,
        string? description,
        int duration,
        decimal rating,
        DateTime? releaseDate,
        string? posterUrl,
        string? backdropUrl,
        string? trailerUrl,
        string? ageRestriction = null)
    {
        Title = title;
        Description = description;
        DurationMinutes = duration;
        Rating = rating;
        ReleaseYear = releaseDate?.Year ?? DateTime.UtcNow.Year;
        PosterUrl = posterUrl;
        BackdropUrl = backdropUrl;
        PosterPublicId = null;
        BackdropPublicId = null;
        TrailerUrl = trailerUrl;
        AgeRestriction = ageRestriction;
    }

    public void SetAgeRestriction(string? ageRestriction)
    {
        AgeRestriction = ageRestriction;
    }
    
    public void AddGenre(Genre genre)
    {
        if (!MovieGenres.Any(x => x.GenreId == genre.Id))
        {
            MovieGenres.Add(MovieGenre.Create(this, genre));
        }
    }

    public void AddCountry(Country country)
    {
        if (!MovieCountries.Any(x => x.CountryId == country.Id))
        {
            MovieCountries.Add(MovieCountry.Create(this, country));
        }
    }

    public void ReplaceCountries(IEnumerable<Country> countries)
    {
        List<Country> selected = countries.ToList();
        foreach (MovieCountry association in MovieCountries.Where(link => selected.All(c => c.Id != link.CountryId)).ToList())
            MovieCountries.Remove(association);
        foreach (Country country in selected) AddCountry(country);
    }

    public void SetOriginalTitle(string? originalTitle)
        => OriginalTitle = string.IsNullOrWhiteSpace(originalTitle) ? null : originalTitle.Trim();

    public void SetOriginalLanguage(EntityId<Language>? languageId)
        => OriginalLanguageId = languageId;

    public void Rename(string newTitle)
    {
        if (string.IsNullOrWhiteSpace(newTitle)) throw new DomainException("Title cannot be empty.");
        Title = newTitle;
    }

    public void UpdateImages(string? posterUrl, string? backdropUrl, string? trailerUrl)
    {
        SetPoster(posterUrl, posterUrl == PosterUrl ? PosterPublicId : null);
        SetBackdrop(backdropUrl, backdropUrl == BackdropUrl ? BackdropPublicId : null);
        SetTrailer(trailerUrl);
    }

    public void SetPoster(string? url, string? publicId)
    {
        PosterUrl = url;
        PosterPublicId = publicId;
    }

    public void SetBackdrop(string? url, string? publicId)
    {
        BackdropUrl = url;
        BackdropPublicId = publicId;
    }

    public void SetTrailer(string? url) => TrailerUrl = url;
    
    public void UpdateSpecs(string? description, int? durationMinutes, decimal? rating, int? releaseYear)
    {
        if (description is not null) Description = description;
        if (durationMinutes.HasValue) DurationMinutes = durationMinutes.Value;
        if (rating.HasValue) Rating = rating.Value;
        if (releaseYear.HasValue) ReleaseYear = releaseYear.Value;
    }
    
    public void SetEmbedding(float[] embedding)
    {
        Embedding = new Vector(embedding);
    }
}
