using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Catalog.Infrastructure.Persistence.Configurations;

public sealed class MovieCountryConfiguration : IEntityTypeConfiguration<MovieCountry>
{
    public void Configure(EntityTypeBuilder<MovieCountry> builder)
    {
        builder.ToTable("movie_countries");
        builder.HasKey(x => new { x.MovieId, x.CountryId });

        builder.Property(x => x.MovieId)
            .HasConversion(x => x.Value, x => new EntityId<Movie>(x));
        builder.HasOne(x => x.Movie)
            .WithMany(x => x.MovieCountries)
            .HasForeignKey(x => x.MovieId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(x => x.CountryId)
            .HasConversion(x => x.Value, x => new EntityId<Country>(x));
        builder.HasOne(x => x.Country)
            .WithMany(x => x.MovieCountries)
            .HasForeignKey(x => x.CountryId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
