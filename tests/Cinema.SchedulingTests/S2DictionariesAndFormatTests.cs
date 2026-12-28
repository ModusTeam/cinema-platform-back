using Cinema.Application.Common.Mappings.Sessions;
using Cinema.Application.Halls.Commands.UpdateHall;
using Cinema.Application.Services;
using Cinema.Application.Sessions.Commands.CreateSession;
using Cinema.Application.Sessions.Commands.RescheduleSession;
using Cinema.Application.Sessions.Dtos;
using Cinema.Application.Technologies.Commands.CreateTechnology;
using Cinema.Catalog.Application.Common.Interfaces;
using Cinema.Catalog.Application.Common.Models.MovieImages;
using Cinema.Catalog.Application.Countries.Commands.CreateCountry;
using Cinema.Catalog.Application.Countries.Queries.GetCountries;
using Cinema.Catalog.Application.Languages.Commands.CreateLanguage;
using Cinema.Catalog.Application.Languages.Queries.GetLanguages;
using Cinema.Catalog.Application.Movies.Commands.CreateMovie;
using Cinema.Catalog.Application.Movies.Commands.UpdateMovie.Commands;
using Cinema.Catalog.Application.Movies.Commands.UpdateMovie.Handlers;
using Cinema.Catalog.Application.Movies.Queries.GetMovieById;
using Cinema.Catalog.Application.Movies.Services;
using Cinema.Catalog.Domain.Constants;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Enums;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Interfaces;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Persistence;
using Cinema.OrdersTests;
using FluentAssertions;
using Hangfire;
using Mapster;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.SchedulingTests;

public class S2DictionariesAndFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void S2_baseline_catalog_matches_exact_spec_counts_and_values()
    {
        S2ReferenceCatalog.BaselineGenres.Should().HaveCount(19);
        S2ReferenceCatalog.BaselineGenres.Distinct(StringComparer.OrdinalIgnoreCase).Should().HaveCount(19);

        S2ReferenceCatalog.BaselineLanguages.Should().HaveCount(12);
        S2ReferenceCatalog.BaselineLanguages.Select(x => x.Code)
            .Should().BeEquivalentTo(["uk", "en", "fr", "de", "es", "it", "pl", "ja", "ko", "zh", "hi", "pt"]);

        S2ReferenceCatalog.BaselineCountries.Should().HaveCount(20);
        S2ReferenceCatalog.BaselineCountries.Select(x => x.Code)
            .Should().OnlyContain(code => code.Length == 2 && code == code.ToUpperInvariant());

        S2ReferenceCatalog.BaselineTechnologies.Should().HaveCount(7);
        S2ReferenceCatalog.BaselineTechnologies.Count(t => t.Type == TechnologyTypes.VideoFormat).Should().Be(2);
        S2ReferenceCatalog.BaselineTechnologies.Count(t => t.Type == TechnologyTypes.Projection).Should().Be(2);
        S2ReferenceCatalog.BaselineTechnologies.Count(t => t.Type == TechnologyTypes.Audio).Should().Be(3);

        S2ReferenceCatalog.BaselineSeatTypes.Should().BeEquivalentTo(["Standard", "Premium", "VIP"]);
    }

    [Fact]
    public async Task Countries_and_languages_support_creation_deduplication_and_listing()
    {
        await using var context = NewContext();

        var createUa = await new CreateCountryCommandHandler(context).Handle(new("ua", "Україна"), Ct);
        createUa.IsSuccess.Should().BeTrue();
        var dupUa = await new CreateCountryCommandHandler(context).Handle(new("UA", "Україна"), Ct);
        dupUa.IsFailure.Should().BeTrue();
        dupUa.Error.Code.Should().Be("Country.DuplicateCode");

        var createUs = await new CreateCountryCommandHandler(context).Handle(new("US", "США"), Ct);
        createUs.IsSuccess.Should().BeTrue();

        var countries = await new GetCountriesQueryHandler(context).Handle(new(), Ct);
        countries.Select(c => c.Code).Should().Equal(["UA", "US"]);

        var createUk = await new CreateLanguageCommandHandler(context).Handle(new("UK", "Українська"), Ct);
        createUk.IsSuccess.Should().BeTrue();
        var dupUk = await new CreateLanguageCommandHandler(context).Handle(new("uk", "Українська"), Ct);
        dupUk.IsFailure.Should().BeTrue();
        dupUk.Error.Code.Should().Be("Language.DuplicateCode");

        var createEn = await new CreateLanguageCommandHandler(context).Handle(new("en", "Англійська"), Ct);
        createEn.IsSuccess.Should().BeTrue();

        var languages = await new GetLanguagesQueryHandler(context).Handle(new(), Ct);
        languages.Select(l => l.Code).Should().Equal(["en", "uk"]);
    }

    [Fact]
    public async Task Movie_supports_multiple_countries_genres_original_language_and_distinguishes_null_from_0_plus()
    {
        await using var context = NewContext();
        var g1 = Genre.Create(null, "Драма");
        var g2 = Genre.Create(null, "Трилер");
        var ua = Country.Create("UA", "Україна");
        var gb = Country.Create("GB", "Велика Британія");
        var en = Language.Create("en", "Англійська");
        context.Genres.AddRange(g1, g2);
        context.Countries.AddRange(ua, gb);
        context.Languages.Add(en);
        await context.SaveChangesAsync(Ct);

        var storage = Substitute.For<IMovieImageStorage>();
        storage.ValidateReferenceAsync(Arg.Any<MovieImageReference>(), Arg.Any<MovieImageKind>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        var handler = new CreateMovieCommandHandler(
            context,
            Substitute.For<IBackgroundJobClient>(),
            new ManualMovieReferences(context, storage),
            NullLogger<CreateMovieCommandHandler>.Instance);

        // Movie 1: 2 genres, 2 countries, original language + original title, AgeRestriction = null (unknown)
        var createdUnknownAge = await handler.Handle(new CreateMovieCommand(
            Title: "Тестовий фільм",
            Description: "Опис фільму",
            DurationMinutes: 120,
            ReleaseYear: 2026,
            Status: MovieStatus.Active,
            GenreIds: [g1.Id.Value, g2.Id.Value],
            AgeRestriction: null,
            CountryIds: [ua.Id.Value, gb.Id.Value],
            OriginalLanguageId: en.Id.Value,
            OriginalTitle: "Test Movie"
        ), Ct);
        createdUnknownAge.IsSuccess.Should().BeTrue();

        // Movie 2: AgeRestriction = "0+" (explicitly distinct from null)
        var createdZeroPlus = await handler.Handle(new CreateMovieCommand(
            Title: "Сімейний фільм",
            Description: "Для всіх",
            DurationMinutes: 95,
            ReleaseYear: 2026,
            Status: MovieStatus.Active,
            GenreIds: [g1.Id.Value],
            AgeRestriction: "0+"
        ), Ct);
        createdZeroPlus.IsSuccess.Should().BeTrue();

        var m1 = (await new GetMovieByIdQueryHandler(context).Handle(new(createdUnknownAge.Value), Ct)).Value;
        m1.MovieGenres.Should().HaveCount(2);
        m1.MovieCountries.Should().HaveCount(2);
        m1.MovieCountries.Select(mc => mc.Country!.Code).Should().BeEquivalentTo(["UA", "GB"]);
        m1.OriginalLanguage!.Code.Should().Be("en");
        m1.OriginalTitle.Should().Be("Test Movie");
        m1.AgeRestriction.Should().BeNull();

        var m2 = (await new GetMovieByIdQueryHandler(context).Handle(new(createdZeroPlus.Value), Ct)).Value;
        m2.AgeRestriction.Should().Be("0+");
        m2.AgeRestriction.Should().NotBe(m1.AgeRestriction);

        // UpdateMovieDetails can replace countries and clear OriginalTitle / AgeRestriction explicitly
        var updateResult = await new UpdateMovieDetailsCommandHandler(context, new ManualMovieReferences(context, storage))
            .Handle(new UpdateMovieDetailsCommand(
                Id: m1.Id.Value,
                Description: null,
                DurationMinutes: null,
                Rating: null,
                ReleaseYear: null,
                AgeRestriction: "0+",
                SetAgeRestriction: true,
                CountryIds: [ua.Id.Value],
                OriginalTitle: null,
                SetOriginalTitle: true
            ), Ct);
        updateResult.IsSuccess.Should().BeTrue();

        var m1Updated = (await new GetMovieByIdQueryHandler(context).Handle(new(m1.Id.Value), Ct)).Value;
        m1Updated.AgeRestriction.Should().Be("0+");
        m1Updated.OriginalTitle.Should().BeNull();
        m1Updated.MovieCountries.Should().ContainSingle(mc => mc.Country!.Code == "UA");
    }

    [Fact]
    public async Task Session_format_and_language_validation_enforces_S2_rules_and_D3_backwards_compatibility()
    {
        await using var context = NewContext();
        var t2d = Technology.New(EntityId<Technology>.New(), "2D", TechnologyTypes.VideoFormat);
        var t3d = Technology.New(EntityId<Technology>.New(), "3D", TechnologyTypes.VideoFormat);
        var t4k = Technology.New(EntityId<Technology>.New(), "4K", TechnologyTypes.Projection);
        var tAtmos = Technology.New(EntityId<Technology>.New(), "Dolby Atmos", TechnologyTypes.Audio);
        var uk = Language.Create("uk", "Українська");
        var en = Language.Create("en", "Англійська");

        var hall2d3d = Hall.Create(EntityId<Hall>.New(), "Grand");
        hall2d3d.UpdateTechnologies([t2d.Id, t3d.Id, t4k.Id, tAtmos.Id]);

        var hall2dOnly = Hall.Create(EntityId<Hall>.New(), "Classic");
        hall2dOnly.UpdateTechnologies([t2d.Id, tAtmos.Id]);

        var movie = Movie.CreateManual("Фільм", "Опис", 100, 2026, MovieStatus.Active);
        var pricing = Pricing.New(EntityId<Pricing>.New(), "Standard");

        context.Technologies.AddRange(t2d, t3d, t4k, tAtmos);
        context.Languages.AddRange(uk, en);
        context.Halls.AddRange(hall2d3d, hall2dOnly);
        context.Movies.Add(movie);
        context.Pricings.Add(pricing);
        await context.SaveChangesAsync(Ct);

        var provider = Substitute.For<IMovieInfoProvider>();
        provider.GetDurationMinutesAsync(movie.Id, Arg.Any<CancellationToken>()).Returns(100);
        var handler = new CreateSessionCommandHandler(new SessionSchedulingService(context, provider), context);
        var baseTime = DateTime.UtcNow.AddDays(3);

        // 1. Hall with 2D/3D allows both 2D and 3D + different audio languages, with and without subtitles
        var s2dUk = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2d3d.Id.Value, pricing.Id.Value, baseTime,
            FormatTechnologyId: t2d.Id.Value, AudioLanguageId: uk.Id.Value, SubtitleLanguageId: null), Ct);
        s2dUk.IsSuccess.Should().BeTrue();

        var s3dEnSubUk = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2d3d.Id.Value, pricing.Id.Value, baseTime.AddHours(3),
            FormatTechnologyId: t3d.Id.Value, AudioLanguageId: en.Id.Value, SubtitleLanguageId: uk.Id.Value, EventType: "PREMIERE"), Ct);
        s3dEnSubUk.IsSuccess.Should().BeTrue();

        // 2. Hall with 2D only rejects 3D
        var s3dRejected = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2dOnly.Id.Value, pricing.Id.Value, baseTime,
            FormatTechnologyId: t3d.Id.Value, AudioLanguageId: uk.Id.Value), Ct);
        s3dRejected.IsFailure.Should().BeTrue();
        s3dRejected.Error.Code.Should().Be("Session.FormatNotSupportedByHall");

        // 3. Reject AUDIO or PROJECTION technology as session format
        var audioAsFormat = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2d3d.Id.Value, pricing.Id.Value, baseTime.AddHours(6),
            FormatTechnologyId: tAtmos.Id.Value), Ct);
        audioAsFormat.IsFailure.Should().BeTrue();
        audioAsFormat.Error.Code.Should().Be("Session.InvalidFormat");

        var projectionAsFormat = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2d3d.Id.Value, pricing.Id.Value, baseTime.AddHours(6),
            FormatTechnologyId: t4k.Id.Value), Ct);
        projectionAsFormat.IsFailure.Should().BeTrue();
        projectionAsFormat.Error.Code.Should().Be("Session.InvalidFormat");

        // 4. D3 backwards compatibility: legacy client omitting format/languages still succeeds
        var legacySession = await handler.Handle(new CreateSessionCommand(
            movie.Id.Value, hall2dOnly.Id.Value, pricing.Id.Value, baseTime.AddHours(6)), Ct);
        legacySession.IsSuccess.Should().BeTrue();

        // 5. Removing 3D technology from hall2d3d is rejected while planned 3D session exists
        var removeTechResult = await new UpdateHallTechnologiesCommandHandler(context)
            .Handle(new UpdateHallTechnologiesCommand(hall2d3d.Id.Value, [t2d.Id.Value, t4k.Id.Value]), Ct);
        removeTechResult.IsFailure.Should().BeTrue();
        removeTechResult.Error.Code.Should().Be("Hall.TechnologyInUseBySessions");

        // Removing unused PROJECTION/AUDIO tech (keeping 2D & 3D) is allowed
        var keepVideoFormats = await new UpdateHallTechnologiesCommandHandler(context)
            .Handle(new UpdateHallTechnologiesCommand(hall2d3d.Id.Value, [t2d.Id.Value, t3d.Id.Value]), Ct);
        keepVideoFormats.IsSuccess.Should().BeTrue();

        // 6. Moving a 3D session to a 2D-only hall via RescheduleSessionCommand is rejected
        var moveIncompatibleHall = await new RescheduleSessionCommandHandler(new SessionSchedulingService(context, provider), context)
            .Handle(new RescheduleSessionCommand(s3dEnSubUk.Value, baseTime.AddDays(1), NewHallId: hall2dOnly.Id.Value), Ct);
        moveIncompatibleHall.IsFailure.Should().BeTrue();
        moveIncompatibleHall.Error.Code.Should().Be("Session.FormatNotSupportedByHall");

        // Moving a 2D session to a 2D-only hall succeeds
        var moveCompatibleHall = await new RescheduleSessionCommandHandler(new SessionSchedulingService(context, provider), context)
            .Handle(new RescheduleSessionCommand(s2dUk.Value, baseTime.AddDays(1), NewHallId: hall2dOnly.Id.Value), Ct);
        moveCompatibleHall.IsSuccess.Should().BeTrue();

        // Verify DTO projection preserves screening metadata
        var persisted3d = await context.Sessions
            .Include(s => s.FormatTechnology)
            .Include(s => s.AudioLanguage)
            .Include(s => s.SubtitleLanguage)
            .SingleAsync(s => s.Id == new EntityId<Session>(s3dEnSubUk.Value), Ct);
        var dto = SessionDto.FromDomainModel(persisted3d);
        dto.FormatTechnologyName.Should().Be("3D");
        dto.AudioLanguageCode.Should().Be("en");
        dto.SubtitleLanguageCode.Should().Be("uk");
        dto.EventType.Should().Be("PREMIERE");
    }

    [Fact]
    public async Task CreateTechnology_rejects_invalid_technology_types_and_duplicates()
    {
        await using var context = NewContext();
        var validator = new CreateTechnologyCommandValidator();
        (await validator.ValidateAsync(new CreateTechnologyCommand("2D", "VIDEO_FORMAT"), Ct)).IsValid.Should().BeTrue();
        (await validator.ValidateAsync(new CreateTechnologyCommand("Laser", "PROJECTION"), Ct)).IsValid.Should().BeTrue();
        (await validator.ValidateAsync(new CreateTechnologyCommand("Dolby Atmos", "AUDIO"), Ct)).IsValid.Should().BeTrue();
        (await validator.ValidateAsync(new CreateTechnologyCommand("Weird", "UNKNOWN_TYPE"), Ct)).IsValid.Should().BeFalse();

        var handler = new CreateTechnologyCommandHandler(context);
        var invalidType = await handler.Handle(new CreateTechnologyCommand("Weird", "UNKNOWN_TYPE"), Ct);
        invalidType.IsFailure.Should().BeTrue();
        invalidType.Error.Code.Should().Be("Technology.InvalidType");

        var ok = await handler.Handle(new CreateTechnologyCommand("2D", "video_format"), Ct);
        ok.IsSuccess.Should().BeTrue();
        var dup = await handler.Handle(new CreateTechnologyCommand("2d", "VIDEO_FORMAT"), Ct);
        dup.IsFailure.Should().BeTrue();
        dup.Error.Code.Should().Be("Technology.Exists");
    }

    private static ApplicationDbContext NewContext() => new S2Context(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class S2Context(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}

public class S2DictionariesPostgresTests(PostgresSchemaTemplate template) : IClassFixture<PostgresSchemaTemplate>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S2_schema_enforces_unique_codes_and_prevents_removing_in_use_hall_format()
    {
        await using HallLayoutDatabase db = await HallLayoutDatabase.CreateAsync(template);
        await using (ApplicationDbContext context = db.NewContext())
        {
            var t2d = Technology.New(EntityId<Technology>.New(), "2D", TechnologyTypes.VideoFormat);
            var t3d = Technology.New(EntityId<Technology>.New(), "3D", TechnologyTypes.VideoFormat);
            var uk = Language.Create("uk", "Українська");
            var ua = Country.Create("UA", "Україна");
            context.Technologies.AddRange(t2d, t3d);
            context.Languages.Add(uk);
            context.Countries.Add(ua);
            await context.SaveChangesAsync(Ct);

            var updateHall = await new UpdateHallTechnologiesCommandHandler(context)
                .Handle(new UpdateHallTechnologiesCommand(db.Hall.Id.Value, [t2d.Id.Value, t3d.Id.Value]), Ct);
            updateHall.IsSuccess.Should().BeTrue();

            var provider = Substitute.For<IMovieInfoProvider>();
            provider.GetDurationMinutesAsync(db.Movie.Id, Arg.Any<CancellationToken>()).Returns(90);
            var created = await new CreateSessionCommandHandler(new SessionSchedulingService(context, provider), context)
                .Handle(new CreateSessionCommand(
                    db.Movie.Id.Value, db.Hall.Id.Value, db.Pricing.Id.Value, DateTime.UtcNow.AddDays(3),
                    FormatTechnologyId: t3d.Id.Value, AudioLanguageId: uk.Id.Value), Ct);
            created.IsSuccess.Should().BeTrue();

            // Removing 3D must fail under PostgreSQL hall lock
            var remove3d = await new UpdateHallTechnologiesCommandHandler(context)
                .Handle(new UpdateHallTechnologiesCommand(db.Hall.Id.Value, [t2d.Id.Value]), Ct);
            remove3d.IsFailure.Should().BeTrue();
            remove3d.Error.Code.Should().Be("Hall.TechnologyInUseBySessions");

            // Mapster ProjectToType<SessionDto> translates new S2 columns on real PostgreSQL
            TypeAdapterConfig mapping = new();
            new SessionMappingConfig().Register(mapping);
            var dto = await context.Sessions.AsNoTracking()
                .Where(s => s.Id == new EntityId<Session>(created.Value))
                .ProjectToType<SessionDto>(mapping)
                .SingleAsync(Ct);
            dto.FormatTechnologyName.Should().Be("3D");
            dto.AudioLanguageCode.Should().Be("uk");
            dto.SubtitleLanguageCode.Should().BeNull();
        }

        // Duplicate country code must be rejected by DB unique constraint
        await using (ApplicationDbContext dupCtx = db.NewContext())
        {
            dupCtx.Countries.Add(Country.Create("UA", "Дубль"));
            Func<Task> saveDup = () => dupCtx.SaveChangesAsync(Ct);
            await saveDup.Should().ThrowAsync<DbUpdateException>();
        }
    }
}
