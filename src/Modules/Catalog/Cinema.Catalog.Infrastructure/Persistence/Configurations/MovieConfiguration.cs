using Cinema.Domain.Common;
using Cinema.Catalog.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cinema.Catalog.Infrastructure.Persistence.Configurations;

public class MovieConfiguration : IEntityTypeConfiguration<Movie>
{
    public void Configure(EntityTypeBuilder<Movie> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id)
            .HasConversion(x => x.Value, x => new EntityId<Movie>(x));

        builder.Property(x => x.ExternalId).IsRequired(false);
        builder.HasIndex(x => x.ExternalId).IsUnique().HasFilter("external_id IS NOT NULL");

        builder.Property(x => x.Title).IsRequired().HasMaxLength(200);
        builder.Property(x => x.OriginalTitle).IsRequired(false).HasMaxLength(200);
        builder.Property(x => x.Description).IsRequired(false).HasMaxLength(2000);
        builder.Property(x => x.DurationMinutes).IsRequired();
        builder.Property(x => x.ReleaseYear).IsRequired();
        builder.Property(x => x.Rating).IsRequired().HasPrecision(4, 2);

        builder.Property(x => x.PosterUrl).IsRequired(false).HasMaxLength(500);
        builder.Property(x => x.BackdropUrl).IsRequired(false).HasMaxLength(500);
        builder.Property(x => x.PosterPublicId).IsRequired(false).HasMaxLength(255);
        builder.Property(x => x.BackdropPublicId).IsRequired(false).HasMaxLength(255);
        builder.Property(x => x.TrailerUrl).IsRequired(false).HasMaxLength(500);
        builder.Property(x => x.AgeRestriction).IsRequired(false).HasMaxLength(10);

        builder.Property(x => x.OriginalLanguageId)
            .HasConversion(
                x => x.HasValue ? x.Value.Value : (Guid?)null,
                x => x.HasValue ? new EntityId<Language>(x.Value) : null);
        builder.HasOne(x => x.OriginalLanguage)
            .WithMany()
            .HasForeignKey(x => x.OriginalLanguageId)
            .OnDelete(DeleteBehavior.Restrict);
        
        builder.OwnsMany(m => m.Cast, a =>
        {
            a.ToJson();
        });
    }

}