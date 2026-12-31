using System.Text.Json;
using Cinema.Application.Common.Contracts;
using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Utils;
using Cinema.Catalog.Domain.Constants;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Enums;
using Cinema.Domain.Common;
using Cinema.Domain.Constants;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Services;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cinema.DbUpdater;

internal sealed record DemoSeedOptions(
    int Seed,
    DateTime ReferenceUtc,
    string EnvironmentName,
    string MockStatePath,
    string RegistryOutPath,
    string FactsOutPath,
    string AdminPassword,
    string StaffPassword,
    string CustomerPassword);

/// <summary>
/// Deterministic, idempotent S1–S8 Platform demo generator (T039, T041, T030).
/// - Strictly forbidden in Production (S6 #23).
/// - Uses DeterministicGuid keyed by (seed, entityKey) so RUN-01 == RUN-03 and RUN-02 creates 0 duplicates.
/// - Preserves changed user passwords on re-run (S6 #24).
/// - Uses real domain pricing (PriceCalculator), aisle layouts (SeatLayoutService), S5 operating policy,
///   and MockPaymentProvider D2 calls so financial reconciliation matches 100%.
/// </summary>
internal sealed class DemoDataGenerator(ApplicationDbContext db, ILogger logger)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private Guid Id(int seed, string key) => DeterministicGuid.Create($"demo:{seed}:{key}");

    public async Task RunAsync(DemoSeedOptions opts, CancellationToken ct)
    {
        if (string.Equals(opts.EnvironmentName, "Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Demo data seeding is strictly forbidden in Production (S6 #23).");

        var refUtc = DateTime.SpecifyKind(opts.ReferenceUtc, DateTimeKind.Utc);
        var kyivTz = S5SchedulePolicy.ResolveTimeZone("Europe/Kyiv");
        var simulator = MockPaymentProvider.CreateSeedBatch(
            Options.Create(new PaymentProviderOptions
            {
                Provider = "Mock",
                MockStatePath = opts.MockStatePath
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MockPaymentProvider>.Instance);
        var priceCalculator = new PriceCalculator();

        logger.LogInformation("Starting deterministic Platform demo seed (seed={Seed}, ref={RefUtc:O})", opts.Seed, refUtc);

        // =====================================================================
        // 1. S2 REFERENCE DICTIONARIES (19 genres, 12 languages, 20 countries, 7 technologies, 3 seat types)
        // =====================================================================
        var genresByName = new Dictionary<string, Genre>(StringComparer.Ordinal);
        for (int i = 0; i < S2ReferenceCatalog.BaselineGenres.Count; i++)
        {
            var name = S2ReferenceCatalog.BaselineGenres[i];
            var gid = new EntityId<Genre>(Id(opts.Seed, $"s2:genre:{name}"));
            var existing = await db.Genres.FirstOrDefaultAsync(g => g.Id == gid || g.Name == name, ct);
            if (existing is null)
            {
                existing = Genre.Create(1000 + i, name, gid);
                db.Genres.Add(existing);
            }
            genresByName[name] = existing;
        }

        var langsByCode = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, name) in S2ReferenceCatalog.BaselineLanguages)
        {
            var lid = new EntityId<Language>(Id(opts.Seed, $"s2:lang:{code}"));
            var existing = await db.Languages.FirstOrDefaultAsync(l => l.Id == lid || l.Code == code, ct);
            if (existing is null)
            {
                existing = Language.Create(code, name, lid);
                db.Languages.Add(existing);
            }
            langsByCode[code] = existing;
        }

        var countriesByCode = new Dictionary<string, Country>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, name) in S2ReferenceCatalog.BaselineCountries)
        {
            var cid = new EntityId<Country>(Id(opts.Seed, $"s2:country:{code}"));
            var existing = await db.Countries.FirstOrDefaultAsync(c => c.Id == cid || c.Code == code, ct);
            if (existing is null)
            {
                existing = Country.Create(code, name, cid);
                db.Countries.Add(existing);
            }
            countriesByCode[code] = existing;
        }

        var techsByName = new Dictionary<string, Technology>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in S2ReferenceCatalog.BaselineTechnologies)
        {
            var tid = new EntityId<Technology>(Id(opts.Seed, $"s2:tech:{name}"));
            var existing = await db.Technologies.FirstOrDefaultAsync(t => t.Id == tid || t.Name == name, ct);
            if (existing is null)
            {
                existing = Technology.New(tid, name, type);
                db.Technologies.Add(existing);
            }
            techsByName[name] = existing;
        }

        var seatTypesByName = new Dictionary<string, SeatType>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in S2ReferenceCatalog.BaselineSeatTypes)
        {
            var stid = new EntityId<SeatType>(Id(opts.Seed, $"s2:seattype:{name}"));
            var existing = await db.SeatTypes.FirstOrDefaultAsync(st => st.Id == stid || st.Name == name, ct);
            if (existing is null)
            {
                existing = SeatType.New(stid, name, $"Категорія місця {name}");
                db.SeatTypes.Add(existing);
            }
            seatTypesByName[name] = existing;
        }

        await db.SaveChangesAsync(ct);

        // =====================================================================
        // 2. S3 CINEMA, 5 HALLS & 600 SERVICEABLE SEATS (382 Std / 145 Prem / 73 VIP)
        // =====================================================================
        var cinemaId = new EntityId<CinemaVenue>(Id(opts.Seed, "s3:cinema:kyiv-center"));
        var cinema = await db.Cinemas.FirstOrDefaultAsync(c => c.Id == cinemaId, ct);
        if (cinema is null)
        {
            cinema = CinemaVenue.Create(
                cinemaId,
                S3ReferenceCatalog.DefaultCinemaName,
                S3ReferenceCatalog.DefaultCinemaCity,
                S3ReferenceCatalog.DefaultCinemaAddress,
                S3ReferenceCatalog.DefaultCinemaTimeZone);
            db.Cinemas.Add(cinema);
            await db.SaveChangesAsync(ct);
        }

        var layoutService = new SeatLayoutService();
        var hallsByName = new Dictionary<string, Hall>(StringComparer.OrdinalIgnoreCase);
        var hallSeatsByName = new Dictionary<string, List<Seat>>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in S3ReferenceCatalog.BaselineHalls)
        {
            var hid = new EntityId<Hall>(Id(opts.Seed, $"s3:hall:{spec.Name}"));
            var hall = await db.Halls.AsSplitQuery().Include(h => h.Seats).Include(h => h.Technologies)
                .FirstOrDefaultAsync(h => h.Id == hid, ct);
            if (hall is null)
            {
                hall = Hall.Create(hid, spec.Name, cinema.Id);
                var rowSeatTypeMap = spec.RowCategories.ToDictionary(
                    kv => kv.Key,
                    kv => seatTypesByName[kv.Value].Id);
                var seats = layoutService.GenerateAisleLayout(
                    spec.Rows,
                    spec.BlockSizes,
                    row => rowSeatTypeMap.GetValueOrDefault(row, seatTypesByName["Standard"].Id),
                    hid,
                    seatIdFactory: (row, number) => new EntityId<Seat>(Id(opts.Seed, $"s3:seat:{spec.Name}:r{row}:n{number}")));
                hall.ApplyLayout(seats);
                db.Halls.Add(hall);

                foreach (var techName in spec.Technologies)
                {
                    db.HallTechnologies.Add(HallTechnology.New(hid, techsByName[techName].Id));
                }
                await db.SaveChangesAsync(ct);
                hallSeatsByName[spec.Name] = seats.OrderBy(s => s.GridY).ThenBy(s => s.GridX).ToList();
            }
            else
            {
                hallSeatsByName[spec.Name] = hall.Seats.OrderBy(s => s.GridY).ThenBy(s => s.GridX).ToList();
            }
            hallsByName[spec.Name] = hall;
        }

        // =====================================================================
        // 3. S4 HYBRID PRICING (Version 1, 24 base prices + surcharges)
        // =====================================================================
        var pricingId = new EntityId<Pricing>(Id(opts.Seed, "s4:pricing:v1"));
        var pricing = await db.Pricings.Include(p => p.PricingItems).FirstOrDefaultAsync(p => p.Id == pricingId, ct);
        if (pricing is null)
        {
            pricing = Pricing.CreateHybridS4(pricingId, "Гібридний тариф S4 v1");
            db.Pricings.Add(pricing);
            var items = S4ReferenceCatalog.BuildBaselinePricingItems(
                pricingId,
                seatTypesByName["Standard"].Id,
                seatTypesByName["Premium"].Id,
                seatTypesByName["VIP"].Id,
                (day, start, stId) => new EntityId<PricingItem>(Id(opts.Seed, $"s4:item:{day}:{start}:{stId.Value}")));
            db.PricingItems.AddRange(items);
            await db.SaveChangesAsync(ct);
            pricing = await db.Pricings.Include(p => p.PricingItems).SingleAsync(p => p.Id == pricingId, ct);
        }

        // =====================================================================
        // 4. S1 HYBRID CATALOG (50 movies = 45 real [20/10/15] + 5 edge-case test)
        // =====================================================================
        var moviesByKey = new Dictionary<string, Movie>(StringComparer.Ordinal);
        foreach (var mSpec in S1CatalogSpec.AllMovies)
        {
            var mid = new EntityId<Movie>(Id(opts.Seed, $"s1:movie:{mSpec.Key}"));
            var movie = await db.Movies.AsSplitQuery().Include(m => m.MovieGenres).Include(m => m.MovieCountries)
                .FirstOrDefaultAsync(m => m.Id == mid, ct);
            if (movie is null)
            {
                movie = Movie.CreateDeterministic(
                    mid, mSpec.ExternalId, mSpec.Title, mSpec.Description,
                    mSpec.DurationMinutes, mSpec.ReleaseYear, mSpec.Status, mSpec.Rating,
                    mSpec.AgeRestriction, mSpec.PosterUrl, mSpec.TrailerUrl, mSpec.OriginalTitle,
                    langsByCode[mSpec.OriginalLanguageCode].Id);
                foreach (var gName in mSpec.Genres) movie.AddGenre(genresByName[gName]);
                foreach (var cCode in mSpec.Countries) movie.AddCountry(countriesByCode[cCode]);
                db.Movies.Add(movie);
            }
            moviesByKey[mSpec.Key] = movie;
        }
        await db.SaveChangesAsync(ct);

        // =====================================================================
        // 5. S6 ROLES, 5 SERVICE ACCOUNTS & 100 SYNTHETIC CUSTOMERS (105 total)
        // =====================================================================
        var rolesByName = new Dictionary<string, IdentityRole<Guid>>(StringComparer.Ordinal);
        foreach (var roleName in Roles.All)
        {
            var existingRole = await db.Roles.FirstOrDefaultAsync(r => r.NormalizedName == roleName.ToUpperInvariant(), ct);
            if (existingRole is null)
            {
                existingRole = new IdentityRole<Guid>
                {
                    Id = Id(opts.Seed, $"s6:role:{roleName}"),
                    Name = roleName,
                    NormalizedName = roleName.ToUpperInvariant(),
                    ConcurrencyStamp = Id(opts.Seed, $"s6:role-stamp:{roleName}").ToString()
                };
                db.Roles.Add(existingRole);
            }
            rolesByName[roleName] = existingRole;
        }
        await db.SaveChangesAsync(ct);

        var hasher = new PasswordHasher<User>();

        // 5 pure service accounts (NO CustomerFacts, NO Loyalty profiles!)
        var serviceUserIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var svc in S6AccountSpec.ServiceAccounts)
        {
            var uid = Id(opts.Seed, $"s6:user:{svc.Key}");
            var existing = await db.Users.FirstOrDefaultAsync(u => u.Id == uid || u.NormalizedEmail == svc.Email.ToUpperInvariant(), ct);
            if (existing is not null && (existing.Id != uid || existing.NormalizedEmail != svc.Email.ToUpperInvariant()))
                throw new InvalidOperationException("Demo account identity conflicts with an existing account.");
            if (existing is null)
            {
                var pwd = svc.Role == Roles.Admin ? opts.AdminPassword : opts.StaffPassword;
                existing = new User
                {
                    Id = uid,
                    UserName = svc.Email,
                    NormalizedUserName = svc.Email.ToUpperInvariant(),
                    Email = svc.Email,
                    NormalizedEmail = svc.Email.ToUpperInvariant(),
                    FirstName = svc.FirstName,
                    LastName = svc.LastName,
                    EmailConfirmed = true,
                    IsActive = true,
                    CreatedAt = refUtc.AddDays(-400),
                    SecurityStamp = Id(opts.Seed, $"s6:sec:{svc.Key}").ToString(),
                    ConcurrencyStamp = Id(opts.Seed, $"s6:conc:{svc.Key}").ToString()
                };
                existing.PasswordHash = hasher.HashPassword(existing, pwd);
                db.Users.Add(existing);
                await db.SaveChangesAsync(ct);
            }
            serviceUserIds[svc.Key] = existing.Id;

            var roleId = rolesByName[svc.Role].Id;
            if (!await db.UserRoles.AnyAsync(ur => ur.UserId == existing.Id && ur.RoleId == roleId, ct))
            {
                db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = existing.Id, RoleId = roleId });
            }

            if (svc.ScopedToCinema && !await db.UserCinemaAssignments.AnyAsync(a => a.UserId == existing.Id && a.CinemaId == cinema.Id, ct))
            {
                db.UserCinemaAssignments.Add(UserCinemaAssignment.Create(existing.Id, cinema.Id));
            }
        }
        await db.SaveChangesAsync(ct);

        // 100 synthetic Ukrainian customers
        var customerSpecs = S6AccountSpec.BuildCustomers(refUtc);
        var controls = customerSpecs.Where(c => c.TargetBalance.HasValue)
            .Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var customerIdsByKey = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var customerSpecsByKey = new Dictionary<string, S6CustomerSeedSpec>(StringComparer.Ordinal);
        var customerFactsExport = new List<object>(100);
        var userRoleId = rolesByName[Roles.User].Id;

        foreach (var cust in customerSpecs)
        {
            var uid = Id(opts.Seed, $"s6:user:{cust.Key}");
            var regUtc = refUtc.AddDays(-cust.RegisteredDaysAgo);
            var existing = await db.Users.FirstOrDefaultAsync(u => u.Id == uid || u.NormalizedEmail == cust.Email.ToUpperInvariant(), ct);
            if (existing is not null && (existing.Id != uid || existing.NormalizedEmail != cust.Email.ToUpperInvariant()))
                throw new InvalidOperationException("Demo account identity conflicts with an existing account.");
            if (existing is null)
            {
                existing = new User
                {
                    Id = uid,
                    UserName = cust.Email,
                    NormalizedUserName = cust.Email.ToUpperInvariant(),
                    Email = cust.Email,
                    NormalizedEmail = cust.Email.ToUpperInvariant(),
                    FirstName = cust.FirstName,
                    LastName = cust.LastName,
                    PhoneNumber = cust.Index % 3 == 0 ? null : $"+38000000{cust.Index:0000}",
                    EmailConfirmed = true,
                    IsActive = true,
                    CreatedAt = regUtc,
                    SecurityStamp = Id(opts.Seed, $"s6:sec:{cust.Key}").ToString(),
                    ConcurrencyStamp = Id(opts.Seed, $"s6:conc:{cust.Key}").ToString()
                };
                existing.PasswordHash = hasher.HashPassword(existing, opts.CustomerPassword);
                existing.RecordRegistration(regUtc);
                Guid registrationId = Id(opts.Seed, $"s6:cfact:{cust.Key}:r1");
                db.CustomerFactRevisions.Add(CustomerFactRevision.Create(registrationId, uid, 1,
                    CustomerFactsEnvelope.FromUser(existing, registrationId, "Registered").ToJson()));
                db.Users.Add(existing);
                await db.SaveChangesAsync(ct);
            }

            if (!await db.UserRoles.AnyAsync(ur => ur.UserId == existing.Id && ur.RoleId == userRoleId, ct))
            {
                db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = existing.Id, RoleId = userRoleId });
            }

            DateTime? dobSetUtc = cust.DobFirstSetDaysAgo.HasValue ? refUtc.AddDays(-cust.DobFirstSetDaysAgo.Value) : null;
            if (cust.DateOfBirth is DateOnly dob && dobSetUtc is DateTime recorded && !existing.DobFirstSetAtUtc.HasValue)
            {
                existing.RecordFirstDateOfBirth(dob, recorded);
                Guid dobId = Id(opts.Seed, $"s6:cfact:{cust.Key}:r2");
                db.CustomerFactRevisions.Add(CustomerFactRevision.Create(dobId, uid, 2,
                    CustomerFactsEnvelope.FromUser(existing, dobId, "DateOfBirthSet").ToJson()));
            }
            customerIdsByKey[cust.Key] = existing.Id;
            customerSpecsByKey[cust.Key] = cust;
            customerFactsExport.Add(new
            {
                index = cust.Index,
                key = cust.Key,
                userId = existing.Id,
                isNamed = cust.IsNamed,
                isControl = controls.Contains(cust.Key),
                targetTier = controls.Contains(cust.Key) ? cust.TargetTier : null,
                targetBalance = cust.TargetBalance,
                scenarioSummary = cust.ScenarioSummary,
                registeredAtUtc = regUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
                dateOfBirth = cust.DateOfBirth?.ToString("yyyy-MM-dd"),
                dobFirstSetAtUtc = dobSetUtc?.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
                goldState = cust.GoldState,
                birthdayTodayState = cust.BirthdayTodayState,
                eventId = Id(opts.Seed, $"s6:cfact:{cust.Key}:r1"),
                dobEventId = dobSetUtc.HasValue ? Id(opts.Seed, $"s6:cfact:{cust.Key}:r2") : (Guid?)null
            });
        }
        await db.SaveChangesAsync(ct);

        // =====================================================================
        // 6. S5 SCHEDULE: EXACT 1,000 BASE SESSIONS (700 Ended / 25 Cancelled / 275 Upcoming)
        //    Non-overlapping per hall, Kyiv operating hours, 5-min grid, exact ratios!
        // =====================================================================
        var hallOrder = new[] { "Grand", "Atmos", "Classic", "Comfort", "Lounge" };
        var halls3D = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Grand", "Atmos", "Comfort" };
        var activeMovies = S1CatalogSpec.AllMovies.Where(m => m.Status == MovieStatus.Active).ToList();
        var comingSoonMovies = S1CatalogSpec.AllMovies.Where(m => m.Status == MovieStatus.ComingSoon).ToList();
        var archivedMovies = S1CatalogSpec.AllMovies.Where(m => m.Status == MovieStatus.Archived).ToList();

        var tech2D = techsByName["2D"];
        var tech3D = techsByName["3D"];
        var langUk = langsByCode["uk"];
        var langEn = langsByCode["en"];
        var refLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(refUtc, kyivTz));

        DateTime KyivSlotToUtc(DateOnly date, int hour, int minute)
        {
            var local = new DateTime(date.Year, date.Month, date.Day, hour, minute, 0, DateTimeKind.Unspecified);
            if (kyivTz.IsInvalidTime(local)) local = local.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(local, kyivTz);
        }

        // 4 well-spaced daily slots per hall (each >= 4h apart, well inside 09:00..23:00 Kyiv!) -> ZERO overlaps even for 240m movies!
        // Slot hours: 09:00, 13:30, 18:00, 22:30 (18:00/19:00 prime slot!)
        (int Hour, int Minute)[] dailySlots = [(9, 0), (13, 30), (18, 0), (22, 15)];

        var endedSessions = new List<Session>(700);
        var cancelledSessions = new List<Session>(25);
        var upcomingSessions = new List<Session>(275);
        var sessionMetaById = new Dictionary<Guid, (string Key, string HallName, bool Is3D, string EventType, DateTime StartUtc, DateTime EndUtc)>();

        async Task<Session> EnsureSessionAsync(
            string key,
            string hallName,
            S1MovieSeedSpec movieSpec,
            DateTime startUtc,
            SessionStatus status,
            bool is3D,
            string eventType,
            Language audioLang,
            Language? subLang)
        {
            var sid = new EntityId<Session>(Id(opts.Seed, $"s5:session:{key}"));
            var existing = await db.Sessions.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == sid, ct);
            var hall = hallsByName[hallName];
            var movie = moviesByKey[movieSpec.Key];
            var fmtTech = is3D ? tech3D : tech2D;

            if (existing is null)
            {
                existing = Session.CreateHistorical(
                    sid,
                    startUtc,
                    movieSpec.DurationMinutes,
                    Session.DefaultPreShowMinutes,
                    Session.DefaultCleaningMinutes,
                    status,
                    movie.Id,
                    hall.Id,
                    pricing.Id,
                    isLoyaltyPaymentAllowed: true,
                    eventType: eventType,
                    formatTechnologyId: fmtTech.Id,
                    audioLanguageId: audioLang.Id,
                    subtitleLanguageId: subLang?.Id);
                db.Sessions.Add(existing);
            }

            if (status == SessionStatus.Ended)
            {
                var compEventId = Id(opts.Seed, $"s5:comp:{key}");
                if (!await db.Set<SessionCompletionFact>().AnyAsync(f => f.SessionId == sid, ct))
                {
                    var endUtc = existing.EndTime!.Value;
                    var env = Cinema.Application.Common.Contracts.SessionCompletedEnvelope.Create(compEventId, sid.Value, endUtc);
                    db.Set<SessionCompletionFact>().Add(SessionCompletionFact.Create(compEventId, sid, endUtc, env.ToJson()));
                }
            }

            sessionMetaById[sid.Value] = (key, hallName, is3D, eventType, existing.StartTime, existing.EndTime!.Value);
            return existing;
        }

        // Pick deterministic S5 language & eventType matching exact ratios across 1,000 sessions:
        // 0..999: 750 2D / 250 3D; 850 uk / 120 orig+ukSub / 30 orig+noSub; 850 STANDARD / 100 PREMIERE / 50 SPECIAL
        int globalSessionIdx = 0;
        (bool Is3D, string EventType, Language Audio, Language? Sub) NextS5Attributes(string hallName, S1MovieSeedSpec movieSpec, bool force3D = false, string? forceEvent = null)
        {
            int idx = globalSessionIdx++;
            bool is3D = force3D || (halls3D.Contains(hallName) && (idx % 12 < 5)); // ~25% overall across 5 halls (3 of 5 support 3D: 3/5 * 5/12 = 25%!)
            string eventType = forceEvent ?? (idx % 20 == 0 ? "SPECIAL" : (idx % 10 == 1 ? "PREMIERE" : "STANDARD"));

            // Language: 85% uk, 12% orig + uk sub, 3% orig without sub; never duplicate uk+uk!
            Language audio;
            Language? sub;
            int langBucket = idx % 100;
            if (langBucket < 85 || string.Equals(movieSpec.OriginalLanguageCode, "uk", StringComparison.OrdinalIgnoreCase))
            {
                audio = langUk;
                sub = null;
            }
            else if (langBucket < 97)
            {
                audio = langsByCode[movieSpec.OriginalLanguageCode];
                sub = langUk;
            }
            else
            {
                audio = langsByCode[movieSpec.OriginalLanguageCode];
                sub = null;
            }
            return (is3D, eventType, audio, sub);
        }

        // A) 700 Ended sessions over days -36 .. -2 (35 days × 5 halls × 4 slots = 700 exact!)
        // Mix Active (75%) and Archived (25%) movies for historical orders (S1 #12)!
        var pastMoviesPool = activeMovies.Concat(archivedMovies).ToList();
        for (int dayOffset = 36; dayOffset >= 2; dayOffset--)
        {
            var date = refLocalDate.AddDays(-dayOffset);
            for (int h = 0; h < 5; h++)
            {
                var hallName = hallOrder[h];
                for (int sl = 0; sl < 4; sl++)
                {
                    int seq = endedSessions.Count;
                    var movieSpec = pastMoviesPool[seq % pastMoviesPool.Count];
                    // Keep durations <= 220m in standard 4h15m grid (use 240m test movie only in last slot 22:15 or with safe spacing)
                    if (movieSpec.DurationMinutes > 200) movieSpec = activeMovies[seq % 10];
                    var (hour, min) = dailySlots[sl];
                    var startUtc = KyivSlotToUtc(date, hour, min);
                    var (is3D, evtType, audio, sub) = NextS5Attributes(hallName, movieSpec);
                    var s = await EnsureSessionAsync($"ended-{seq:000}", hallName, movieSpec, startUtc, SessionStatus.Ended, is3D, evtType, audio, sub);
                    endedSessions.Add(s);
                }
            }
        }

        // Cancelled screenings and their incidents must precede the snapshot.
        // First 15: cinema cancellation before start; Last 10: emergency interruption finalized to Cancelled!
        var adminId = serviceUserIds["svc-admin"];
        for (int c = 0; c < 25; c++)
        {
            var hallName = hallOrder[c % 5];
            var date = refLocalDate.AddDays(-1);
            var startUtc = KyivSlotToUtc(date, 10 + (c % 5) * 2, 0);
            var movieSpec = activeMovies[c % activeMovies.Count];
            var (is3D, evtType, audio, sub) = NextS5Attributes(hallName, movieSpec);
            var s = await EnsureSessionAsync($"cancelled-{c:00}", hallName, movieSpec, startUtc, SessionStatus.Cancelled, is3D, evtType, audio, sub);
            cancelledSessions.Add(s);

            if (!await db.SessionIncidents.AnyAsync(i => i.SessionId == s.Id, ct))
            {
                bool emergency = c >= 15;
                db.SessionIncidents.Add(SessionIncident.Open(
                    s.Id,
                    emergency ? SessionIncidentTypes.EmergencyInterruption : SessionIncidentTypes.CinemaCancellation,
                    emergency ? "Аварійне припинення показу (технічна несправність проєктора)" : "Скасування сеансу кінотеатром до початку",
                    adminId,
                    emergency ? startUtc.AddMinutes(10) : startUtc.AddHours(-1),
                    s.EndTime,
                    s.OccupancyEndTime,
                    SessionIncidentResolutions.Cancelled));
            }
        }

        // C) 275 Upcoming sessions over days +1 .. +15 (13 full days × 20 = 260 + 15 on day +14 = 275!)
        // Reserve Saturday 19:00 Kyiv 3D Premiere in Grand for S4 mixed control purchase!
        var nextSaturday = refLocalDate.AddDays(1);
        while (nextSaturday.DayOfWeek != DayOfWeek.Saturday) nextSaturday = nextSaturday.AddDays(1);
        Guid mixedControlSessionId = Guid.Empty;

        for (int dayOffset = 1; dayOffset <= 15 && upcomingSessions.Count < 275; dayOffset++)
        {
            var date = refLocalDate.AddDays(dayOffset);
            for (int h = 0; h < 5 && upcomingSessions.Count < 275; h++)
            {
                var hallName = hallOrder[h];
                for (int sl = 0; sl < 4 && upcomingSessions.Count < 275; sl++)
                {
                    int seq = upcomingSessions.Count;
                    bool isMixedS4Control = (date == nextSaturday && hallName == "Grand" && sl == 2);
                    var movieSpec = isMixedS4Control
                        ? activeMovies[0] // Дюна: Частина друга (3D Premiere!)
                        : (dayOffset >= 10 && sl == 2)
                            ? comingSoonMovies[seq % comingSoonMovies.Count] // ComingSoon pre-sale!
                            : activeMovies[seq % activeMovies.Count];
                    if (movieSpec.DurationMinutes > 200 && sl < 3) movieSpec = activeMovies[0];

                    var (hour, min) = isMixedS4Control ? (19, 0) : dailySlots[sl];
                    var startUtc = KyivSlotToUtc(date, hour, min);
                    var (is3D, evtType, audio, sub) = NextS5Attributes(
                        hallName, movieSpec,
                        force3D: isMixedS4Control,
                        forceEvent: isMixedS4Control ? "PREMIERE" : null);

                    var status = dayOffset <= 14 || evtType == "PREMIERE"
                        ? SessionStatus.OpenForSales
                        : SessionStatus.Scheduled;
                    var s = await EnsureSessionAsync($"upcoming-{seq:000}", hallName, movieSpec, startUtc, status, is3D, evtType, audio, sub);
                    upcomingSessions.Add(s);
                    if (isMixedS4Control) mixedControlSessionId = s.Id.Value;
                }
            }
        }

        // Fallback if nextSaturday wasn't hit inside slots (always hit since 1..15 contains >=2 Saturdays!)
        await db.SaveChangesAsync(ct);

        // =====================================================================
        // 7. S7 & S8 ORDERS (2,000) & TICKETS (4,500) + CONCENTRATED OCCUPANCY B
        //    + 1,430 MOCK PAYMENT ATTEMPTS + 120 REFUNDS + DEMO-01..20 REGISTRY
        // =====================================================================
        // Exact arithmetically verified size plans per status from plan.md § S7:
        // Total = 2,000 orders, 4,500 tickets!
        static List<int> ExpandSizes(int c1, int c2, int c3, int c4, int c5, int c10)
        {
            var list = new List<int>(c1 + c2 + c3 + c4 + c5 + c10);
            for (int i = 0; i < c10; i++) list.Add(10);
            for (int i = 0; i < c5; i++) list.Add(5);
            for (int i = 0; i < c4; i++) list.Add(4);
            for (int i = 0; i < c3; i++) list.Add(3);
            for (int i = 0; i < c2; i++) list.Add(2);
            for (int i = 0; i < c1; i++) list.Add(1);
            return list;
        }

        var seatTypeNameById = seatTypesByName.ToDictionary(kv => kv.Value.Id, kv => kv.Key);
        var assigned = new Dictionary<string, int> { ["Standard"] = 0, ["Premium"] = 0, ["VIP"] = 0 };
        var classTargets = new Dictionary<string, int> { ["Standard"] = 2925, ["Premium"] = 1125, ["VIP"] = 450 };
        int allocated = 0;
        var usedSeatTracker = new Dictionary<Guid, HashSet<Guid>>();
        bool TryClaimSeats(Session session, string hallName, int count, Func<Seat, bool>? filter, out List<Seat> claimed)
        {
            claimed = [];
            if (!usedSeatTracker.TryGetValue(session.Id.Value, out var taken))
            {
                taken = new HashSet<Guid>();
                usedSeatTracker[session.Id.Value] = taken;
            }
            var seats = hallSeatsByName[hallName];
            var groups = seats.Where(s => !taken.Contains(s.Id.Value) && (filter is null || filter(s)))
                .GroupBy(s => seatTypeNameById[s.SeatTypeId]).ToDictionary(g => g.Key, g => new Queue<Seat>(g));
            if (groups.Values.Sum(q => q.Count) < count) return false;
            for (var i = 0; i < count; i++)
            {
                // Fill the largest cumulative shortfall. Reserve VIP capacity early since Classic has none.
                var category = groups.Keys.Where(k => groups[k].Count > 0)
                    .MaxBy(k => Math.Min(classTargets[k], (allocated + 1) * classTargets[k] / 4500m + (k == "VIP" ? 5 : 0)) - assigned[k])!;
                var seat = groups[category].Dequeue();
                taken.Add(seat.Id.Value);
                claimed.Add(seat);
                assigned[category]++;
                allocated++;
            }
            return true;
        }

        var standardSeatTypeId = seatTypesByName["Standard"].Id;

        var exportedOrders = new List<object>(2000);
        var customers = customerSpecs.ToDictionary(c => customerIdsByKey[c.Key]);
        // Only budget the minimum base rate. Actual FEFO funding is enforced by Loyalty.
        var budget = new Dictionary<Guid, int>();
        var reservedBuyers = new[] { "cust-gold-used", "cust-vip", "cust-silver", "cust-gold-review", "cust-gold-pending", "cust-mixed" }
            .Select(key => customerIdsByKey[key]).ToHashSet();
        int additionalDiscounts = 0;
        var timeline = new List<(DateTime At, Func<Task> Execute)>();
        var orderIds = new List<EntityId<Order>>();
        var completedIds = new HashSet<EntityId<Order>>();
        HashSet<EntityId<Order>> existingOrders = [];
        var payRegistry = new List<object>(10);
        var demoRegistry = new Dictionary<string, object>(StringComparer.Ordinal);
        int ordersInsertedOrPresent = 0;

        // Track dedicated upcoming sessions for concentrated occupancy B & DEMO-01..06:
        Session FindUpcomingByHall(string hallName, int skip = 0)
            => upcomingSessions.Where(s => s.HallId == hallsByName[hallName].Id && s.Id.Value != mixedControlSessionId).Skip(skip).First();

        var sessDemo01EmptyClassic = FindUpcomingByHall("Classic", 0);        // 0/120
        var sessDemo02SoldOutLounge = FindUpcomingByHall("Lounge", 0);      // 50/50 SoldOut
        var sessSoldOutClassic = FindUpcomingByHall("Classic", 1);          // 120/120 SoldOut
        var sessDemo03LastSeatGrand = FindUpcomingByHall("Grand", 0);       // 179/180 (1 seat left)
        var sessGrand178 = FindUpcomingByHall("Grand", 1);                  // 178/180
        var sessGrand18 = FindUpcomingByHall("Grand", 2);                   // 18/180
        var sessAtmos120 = FindUpcomingByHall("Atmos", 0);                  // 120/150
        var sessComfort60 = FindUpcomingByHall("Comfort", 0);               // 60/100
        var sessDemo04OnlyVipLounge = FindUpcomingByHall("Lounge", 1);      // 30/50 (all Std+Prem sold -> only 20 VIP left!)
        var sessDemo05OnlyStdComfort = FindUpcomingByHall("Comfort", 1);    // 40/100 (all Prem+VIP sold -> only 60 Std left!)
        var sessDemo06NoAdjacentComfort = FindUpcomingByHall("Comfort", 2); // 50/100 checkerboard -> NO 2 adjacent seats!

        var temporaryLounge = FindUpcomingByHall("Lounge", 2);
        var protectedUpcomingIds = new HashSet<Guid>
        {
            mixedControlSessionId,
            temporaryLounge.Id.Value,
            sessDemo01EmptyClassic.Id.Value,
            sessDemo02SoldOutLounge.Id.Value,
            sessSoldOutClassic.Id.Value,
            sessDemo03LastSeatGrand.Id.Value,
            sessGrand178.Id.Value,
            sessGrand18.Id.Value,
            sessAtmos120.Id.Value,
            sessComfort60.Id.Value,
            sessDemo04OnlyVipLounge.Id.Value,
            sessDemo05OnlyStdComfort.Id.Value,
            sessDemo06NoAdjacentComfort.Id.Value
        };
        var generalUpcomingSessions = upcomingSessions.Where(s => !protectedUpcomingIds.Contains(s.Id.Value)).ToList();

        // Historical checkout inputs are cash ranges in UAH. Seat combinations must
        // actually exist under S4. No points or tier are granted by Platform.
        var historySessions = new List<Session>();
        var historyOrders = new List<object>();
        var historyIds = new List<EntityId<Order>>();
        var historySimulator = MockPaymentProvider.CreateSeedBatch(
            Options.Create(new PaymentProviderOptions { Provider = "Mock", MockStatePath = opts.MockStatePath + ".history" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MockPaymentProvider>.Instance);

        async Task ArchiveAsync(string buyer, DateOnly day, int minimum, int maximum,
            bool premiere = false, int spend = 0, bool reverse = false, bool fixedDay = false)
        {
            var key = $"history-{buyer}-{day:yyyyMMdd}";
            var movie = archivedMovies[historySessions.Count % archivedMovies.Count];
            var eventType = premiere ? "PREMIERE" : "STANDARD";
            var seats = hallSeatsByName["Grand"].GroupBy(s => seatTypeNameById[s.SeatTypeId])
                .ToDictionary(group => group.Key, group => group.ToArray());
            for (int offset = 0; offset < (fixedDay ? 1 : 7); offset++)
            foreach (int hour in new[] { 18, 13, 8, 20 })
            foreach (bool is3D in new[] { false, true })
            {
                var start = KyivSlotToUtc(day.AddDays(-offset), hour, 0);
                if (historySessions.Any(s => Math.Abs((s.StartTime - start).TotalHours) < 5)) continue;
                decimal Price(string type) => priceCalculator.CalculateTicketPrice(pricing,
                    seatTypesByName[type].Id, start, is3D ? "3D" : "2D", eventType,
                    S3ReferenceCatalog.DefaultCinemaTimeZone).TotalPrice;
                var standard = Price("Standard");
                var premium = Price("Premium");
                var vip = Price("VIP");
                for (int count = 1; count <= 10; count++)
                for (int v = 0; v <= count; v++)
                for (int p = 0; p <= count - v; p++)
                {
                    int s = count - v - p;
                    decimal cash = s * standard + p * premium + v * vip - spend;
                    if (cash < minimum || cash > maximum) continue;
                    var selection = seats["Standard"].Take(s).Concat(seats["Premium"].Take(p))
                        .Concat(seats["VIP"].Take(v)).ToList();
                    var session = await EnsureSessionAsync(key, "Grand", movie, start, SessionStatus.Ended,
                        is3D, eventType, langUk, null);
                    historySessions.Add(session);
                    PlanOrder(key, reverse ? "refunded" : "paid_completed", customerIdsByKey["cust-" + buyer],
                        session, selection, reverse ? OrderStatus.Cancelled : OrderStatus.Paid,
                        reverse ? TicketStatus.Refunded : TicketStatus.Valid, start.AddHours(-3),
                        pointsToUse: spend, createPaymentAttempt: true, createRefund: reverse,
                        refundReason: reverse ? "support" : null, historical: true);
                    return;
                }
            }
            throw new InvalidOperationException($"No S4 checkout for {key}, cash {minimum}..{maximum}.");
        }

        async Task PlanHistoryAsync()
        {
            DateOnly Ago(int days) => refLocalDate.AddDays(-days);
            await ArchiveAsync("bronze", Ago(38), 2500, 2530);
            await ArchiveAsync("silver", Ago(94), 3600, 3610, true);
            await ArchiveAsync("silver", Ago(84), 3550, 3560, true);
            await ArchiveAsync("birthday", Ago(72), 4000, 4030);
            // At 1,800 UAH the BRONZE premiere earns 81, breaking the 80 − 50 reversal.
            await ArchiveAsync("debt", Ago(61), 1780, 1799, true, reverse: true);
            foreach (var buyer in new[] { "gold", "gold-used", "mixed" })
            {
                await ArchiveAsync(buyer, Ago(200), 3600, 3620);
                await ArchiveAsync(buyer, Ago(180), 3600, 3620, spend: buyer == "gold-used" ? 100 : 0);
                if (buyer == "gold-used")
                {
                    await ArchiveAsync(buyer, Ago(150), 560, 570);
                    continue;
                }
                await ArchiveAsync(buyer, Ago(140), 3480, 3490);
                await ArchiveAsync(buyer, Ago(120), 3480, 3490);
            }
            await ArchiveAsync("expired", Ago(820), 2690, 2710, true);
            await ArchiveAsync("expired", Ago(805), 2690, 2710, true);
            await ArchiveAsync("expired", Ago(785), 200, 220, spend: 100);
            foreach (var (days, min, max) in new[] { (1,890,910), (3,780,790), (7,1120,1130),
                         (14,560,570), (30,1560,1570), (90,1340,1349) })
                await ArchiveAsync("expiring", refLocalDate.AddDays(days).AddYears(-1), min, max,
                    premiere: true, fixedDay: true);
        }

        (Guid OrderId, decimal CashPaid, int PointsUsed, decimal GoldDiscount) PlanOrder(
            string key,
            string category,
            Guid userId,
            Session session,
            List<Seat> seats,
            OrderStatus targetOrderStatus,
            TicketStatus targetTicketStatus,
            DateTime bookingTimeUtc,
            int pointsToUse = 0,
            bool applyGold = false,
            bool createPaymentAttempt = false,
            MockPaymentBehavior paymentBehavior = MockPaymentBehavior.Success,
            string? declineReasonCode = null,
            bool createRefund = false,
            string? refundReason = null,
            bool markPartialUsedBeforeRefund = false,
            int usedTicketCount = 0, bool historical = false)
        {
            var oid = new EntityId<Order>(Id(opts.Seed, $"s7:order:{key}"));
            if (bookingTimeUtc > refUtc || seats.Count is < 1 or > 10 || seats.DistinctBy(s => s.Id).Count() != seats.Count ||
                seats.Any(s => s.HallId != session.HallId))
                throw new InvalidOperationException($"Invalid booking {key}.");
            if (bookingTimeUtc < refUtc.AddDays(-customers[userId].RegisteredDaysAgo))
                userId = NextActiveCustomer(bookingTimeUtc);
            (historical ? historyIds : orderIds).Add(oid);
            if (!historical && category == "paid_completed") completedIds.Add(oid);
            var meta = sessionMetaById[session.Id.Value];
            var fmtName = meta.Is3D ? "3D" : "2D";

            var breakdowns = new Dictionary<EntityId<Seat>, TicketPriceBreakdown>(seats.Count);
            var prices = new Dictionary<EntityId<Seat>, decimal>(seats.Count);
            decimal standardPrice = priceCalculator.CalculateTicketPrice(
                pricing, standardSeatTypeId, session.StartTime, fmtName, session.EventType, S3ReferenceCatalog.DefaultCinemaTimeZone).TotalPrice;

            foreach (var seat in seats)
            {
                var b = priceCalculator.CalculateTicketPrice(
                    pricing, seat.SeatTypeId, session.StartTime, fmtName, session.EventType, S3ReferenceCatalog.DefaultCinemaTimeZone);
                breakdowns[seat.Id] = b;
                prices[seat.Id] = b.TotalPrice;
            }

            decimal totalBeforeGold = prices.Values.Sum();
            decimal goldDiscount = 0m;
            Seat? goldSeat = null;
            if (applyGold)
            {
                goldSeat = seats
                    .Where(s => seatTypeNameById[s.SeatTypeId] is "VIP" or "Premium" && prices[s.Id] > standardPrice)
                    .OrderByDescending(s => prices[s.Id] - standardPrice)
                    .ThenBy(s => s.Id.Value)
                    .FirstOrDefault();
                if (goldSeat is not null)
                    goldDiscount = prices[goldSeat.Id] - standardPrice;
            }

            decimal afterGold = totalBeforeGold - goldDiscount;
            int actualPoints = Math.Min(pointsToUse, (int)Math.Floor(afterGold / 2m));
            if (actualPoints < 25) actualPoints = 0;
            decimal cashPaid = afterGold - actualPoints;
            if (!historical && category == "paid_completed")
            {
                var reward = Math.Min(200, (int)decimal.Floor(cashPaid * 0.03m));
                timeline.Add((meta.EndUtc, () =>
                {
                    budget[userId] = budget.GetValueOrDefault(userId) + reward;
                    return Task.CompletedTask;
                }));
            }

            timeline.Add((bookingTimeUtc, ExecuteAsync));
            return (oid.Value, cashPaid, actualPoints, goldDiscount);

            async Task ExecuteAsync()
            {
                var provider = historical ? historySimulator : simulator;
                bool ordinary = category == "paid_future" && !applyGold && pointsToUse == 0 &&
                    additionalDiscounts < 274 && customers[userId].Key != "cust-bulk";
                if (ordinary || (createRefund && pointsToUse > 0))
                {
                    var selected = budget.Where(pair => !reservedBuyers.Contains(pair.Key) && pair.Value >= 25)
                        .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).FirstOrDefault();
                    actualPoints = selected.Value >= 25 ? 25 : 0;
                    if (actualPoints > 0)
                    {
                        userId = selected.Key;
                        budget[userId] -= actualPoints;
                        if (ordinary) additionalDiscounts++;
                    }
                    cashPaid = afterGold - actualPoints;
                }
                if (createRefund && actualPoints > 0 && userId == customerIdsByKey["cust-refund"])
                    demoRegistry.TryAdd("DEMO-10", new
                    {
                        name = "Повне повернення", account = "refund@demo.example", orderId = oid.Value,
                        sessionId = session.Id.Value, expected = "Order Cancelled, Ticket Refunded, гроші й бали відновлені"
                    });
                string payKey = historical ? $"archive-{opts.Seed}-{key}" : $"pay-demo-{opts.Seed}-{key}";
                var attemptId = Id(opts.Seed, $"s8:attempt:{key}");
                var refundId = Id(opts.Seed, $"s8:refund:{key}");
                RefundOperation? operation = null;
                RefundProviderObservation? observation = null;
                string? providerPaymentId = null;

                if (createPaymentAttempt && cashPaid > 0m)
                {
                    // Execute through MockPaymentProvider D2 contract (idempotent on key!)
                    await provider.PrepareScenarioAsync(
                        payKey,
                        new MockScenarioConfig(paymentBehavior, declineReasonCode, OrderReference: oid.Value.ToString("D")),
                        ct);

                    try
                    {
                        provider.SetSeedOperationTime(bookingTimeUtc.AddMinutes(1));
                        var payRes = await provider.CreatePaymentAsync(
                            new CreatePaymentProviderRequest(Id(opts.Seed, $"s8:attempt:{key}"), payKey, cashPaid, "UAH", "demo_synthetic_method"),
                            ct);
                        if (payRes.Status == PaymentProviderStatus.Conflict)
                            throw new InvalidOperationException($"Payment replay conflict for {key}.");
                        if ((createRefund || targetOrderStatus == OrderStatus.Paid) &&
                            (payRes.Status != PaymentProviderStatus.Succeeded || payRes.Amount != cashPaid || payRes.Currency != "UAH"))
                            throw new InvalidOperationException($"Payment was not confirmed for {key}.");
                        // Preserve what Platform observed on the first delivery, even after lookup.
                        providerPaymentId = paymentBehavior is MockPaymentBehavior.TimeoutAfterSuccess or MockPaymentBehavior.TimeoutAfterDecline
                            ? null : payRes.ProviderPaymentId;
                    }
                    catch (TimeoutException)
                    {
                        // TimeoutAfterSuccess (PAY-06) / TimeoutAfterDecline (PAY-07): simulator persisted decision, Platform sees Unknown!
                        providerPaymentId = null;
                    }

                    if (createRefund && providerPaymentId is not null)
                    {
                        var approved = historical ? refUtc.AddMinutes(-10) : refundReason switch
                        {
                            "emergency_interruption" => session.StartTime.AddMinutes(10),
                            "cinema_prestart_cancel" => session.StartTime.AddHours(-1),
                            _ => bookingTimeUtc.AddHours(1)
                        };
                        operation = RefundOperation.Create(refundId, oid.Value, userId, session.Id.Value, providerPaymentId,
                            cashPaid, "UAH", bookingTimeUtc.AddMinutes(1), approved,
                            refundReason == "client_self_cancel" ? userId : adminId, refundReason!,
                            JsonSerializer.Serialize(new { session.StartTime, refundReason, bookingTimeUtc }));
                        var claim = Id(opts.Seed, $"s8:claim:{key}");
                        if (!operation.TryClaim(claim, approved, TimeSpan.FromMinutes(1)))
                            throw new InvalidOperationException($"Cannot claim refund for {key}.");
                        provider.SetSeedOperationTime(approved);
                        var refund = await provider.CreateRefundAsync(
                            new CreateRefundProviderRequest(refundId, operation.ProviderKey, providerPaymentId, cashPaid, "UAH"),
                            ct);
                        if (refund.Status != PaymentProviderStatus.Succeeded || string.IsNullOrWhiteSpace(refund.ProviderRefundId)
                            || refund.Amount != cashPaid || refund.Currency != "UAH")
                            throw new InvalidOperationException($"Refund was not confirmed for {key}.");
                        operation.Resolve(RefundState.Succeeded, approved, null);
                        observation = RefundProviderObservation.Create(refundId, claim, RefundState.Succeeded,
                            refund.ProviderRefundId, null, approved, approved);
                    }
                }

                if (cashPaid > 0 && (createRefund || targetOrderStatus == OrderStatus.Paid) && string.IsNullOrWhiteSpace(providerPaymentId))
                    throw new InvalidOperationException($"Payment reference missing for {key}.");

                if (!existingOrders.Contains(oid))
                {
                    var order = Order.New(oid, totalBeforeGold, userId, session.Id, bookingTimeUtc);
                    if (createPaymentAttempt)
                    {
                        var started = bookingTimeUtc.AddMinutes(1);
                        var attempt = CheckoutAttempt.Start(order, goldSeat != null, actualPoints > 0,
                            payKey, nowUtc: started, attemptId: attemptId);
                        if (goldSeat != null)
                        {
                            order.BeginGoldCheckout(Id(opts.Seed, $"s7:ticket:{key}:{seats.IndexOf(goldSeat)}"), prices[goldSeat.Id]);
                            order.ConfirmGoldUse();
                            order.ApplyGoldDiscount(goldDiscount);
                            order.BeginGoldPayment();
                        }
                        if (actualPoints > 0)
                            attempt.BeginDebit(order, actualPoints, DeterministicGuid.Create($"deduct-{oid.Value}").ToString(), cashPaid, "UAH");
                        attempt.BeginPaymentDispatch(order, payKey, cashPaid, "UAH", started);
                        if (targetOrderStatus == OrderStatus.Paid || createRefund)
                        {
                            attempt.ObservePaymentSucceeded(order, providerPaymentId!);
                            order.CompleteGoldCheckout();
                            attempt.Close(order, closedAtUtc: started);
                        }
                        else if (targetOrderStatus == OrderStatus.Failed)
                        {
                            attempt.ObservePaymentDeclined(order);
                            attempt.Close(order, closedAtUtc: started);
                        }
                        else if (targetOrderStatus == OrderStatus.PaymentOutcomeUnknown)
                            attempt.ObservePaymentUnknown(order);
                        db.CheckoutAttempts.Add(attempt);
                        if (operation != null && observation != null)
                        {
                            db.RefundOperations.Add(operation);
                            db.Set<RefundProviderObservation>().Add(observation);
                        }
                    }
                    if (actualPoints > 0) order.ApplyLoyaltyDiscount(actualPoints);

                    switch (targetOrderStatus)
                    {
                        case OrderStatus.Paid:
                            order.MarkAsPaid(providerPaymentId ?? $"points-{oid.Value:N}", cashPaid > 0m ? "UAH" : null, bookingTimeUtc.AddMinutes(1));
                            break;
                        case OrderStatus.PaymentProcessing:
                            break;
                        case OrderStatus.PaymentOutcomeUnknown:
                            order.MarkPaymentOutcomeUnknown();
                            break;
                        case OrderStatus.Failed:
                            order.MarkAsFailed();
                            break;
                        case OrderStatus.Expired:
                            order.MarkAsExpired();
                            break;
                        case OrderStatus.Cancelled:
                            if (createRefund)
                                order.MarkAsPaid(providerPaymentId ?? $"points-{oid.Value:N}", cashPaid > 0m ? "UAH" : null, bookingTimeUtc.AddMinutes(1));
                            order.MarkAsCancelled();
                            break;
                    }

                    db.Orders.Add(order);

                    for (int ti = 0; ti < seats.Count; ti++)
                    {
                        var seat = seats[ti];
                        var b = breakdowns[seat.Id];
                        var tid = new EntityId<Ticket>(Id(opts.Seed, $"s7:ticket:{key}:{ti}"));
                        var ticket = Ticket.Reserve(tid, b.TotalPrice, oid, session.Id, seat.Id, seatTypeNameById[seat.SeatTypeId]);
                        ticket.SetPricingBreakdown(b.BasePrice, b.FormatSurcharge, b.EventSurcharge, standardPrice, b.PricingVersion);
                        if (goldSeat is not null && seat.Id == goldSeat.Id)
                            ticket.ApplyGoldUpgrade(standardPrice);

                        switch (targetTicketStatus)
                        {
                            case TicketStatus.Valid:
                                ticket.ConfirmPurchase(order);
                                if (ti < usedTicketCount)
                                    ticket.MarkAsUsed(session.StartTime.AddMinutes(-10));
                                break;
                            case TicketStatus.Used:
                                ticket.ConfirmPurchase(order);
                                ticket.MarkAsUsed(session.StartTime.AddMinutes(-10));
                                break;
                            case TicketStatus.Released:
                                ticket.ReleaseReservation(order);
                                break;
                            case TicketStatus.Refunded:
                                // Confirm via synthetic paid state then refund cleanly (preserving S5.1 Used proof if emergency!)
                                var tempPaidOrder = Order.New(oid, totalBeforeGold, userId, session.Id, bookingTimeUtc);
                                tempPaidOrder.MarkAsPaid(providerPaymentId ?? $"points-{oid.Value:N}", cashPaid > 0m ? "UAH" : null, bookingTimeUtc.AddMinutes(1));
                                ticket.ConfirmPurchase(tempPaidOrder);
                                if (markPartialUsedBeforeRefund && ti == 0)
                                {
                                    ticket.MarkAsUsed(session.StartTime.AddMinutes(-5));
                                    ticket.MarkAsRefundedForSessionIncident();
                                }
                                else
                                {
                                    ticket.MarkAsRefunded();
                                }
                                break;
                        }

                        db.Tickets.Add(ticket);
                    }
                }

                ordersInsertedOrPresent++;
                int vipCount = seats.Count(s => seatTypeNameById[s.SeatTypeId] == "VIP");
                (historical ? historyOrders : exportedOrders).Add(new
                {
                    key,
                    category,
                    orderId = oid.Value,
                    userId,
                    sessionId = session.Id.Value,
                    hallName = meta.HallName,
                    eventType = meta.EventType,
                    is3D = meta.Is3D,
                    sessionStartUtc = meta.StartUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
                    sessionEndUtc = meta.EndUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
                    orderStatus = targetOrderStatus.ToString(),
                    seatIds = seats.Select(s => s.Id.Value).ToArray(),
                    ticketCount = seats.Count,
                    vipTicketCount = vipCount,
                    totalBeforeGold,
                    goldDiscount,
                    goldApplied = goldDiscount > 0m,
                    goldSeatClass = goldSeat is not null ? seatTypeNameById[goldSeat.SeatTypeId] : null,
                    pointsUsed = actualPoints,
                    cashPaid,
                    currency = cashPaid > 0m ? "UAH" : null,
                    attemptId = createPaymentAttempt ? (Guid?)attemptId : null,
                    debitKey = actualPoints > 0 ? DeterministicGuid.Create($"deduct-{oid.Value}").ToString() : null,
                    refundKey = actualPoints > 0 && createRefund ? DeterministicGuid.Create($"refund-{oid.Value}").ToString() : null,
                    refundOperationId = operation?.Id,
                    refundAtUtc = operation?.ApprovedAtUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    paymentKey = createPaymentAttempt ? payKey : null,
                    providerPaymentId,
                    declineReasonCode,
                    refunded = createRefund,
                    refundReason,
                    bookingTimeUtc = bookingTimeUtc.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ")
                });
            }
        }

        // ---------------------------------------------------------------------
        // 7A. FUTURE PAID ORDERS (550 orders / 1,250 Valid tickets) — includes Concentrated Occupancy B!
        // ---------------------------------------------------------------------
        var futureSizes = ExpandSizes(144, 253, 70, 55, 22, 6);
        // Carve out exact seat counts for our concentrated occupancy showcase sessions first!
        var concentratedTargets = new List<(string Label, Session Sess, string Hall, int SeatsNeeded, Func<Seat, bool>? Filter)>
        {
            ("DEMO-02-Lounge-50of50", sessDemo02SoldOutLounge, "Lounge", 50, null),
            ("DEMO-07-Lounge-45of50", temporaryLounge, "Lounge", 45, null),
            ("Classic-120of120", sessSoldOutClassic, "Classic", 120, null),
            ("DEMO-03-Grand-179of180", sessDemo03LastSeatGrand, "Grand", 179, null),
            ("Grand-178of180", sessGrand178, "Grand", 178, null),
            ("Grand-18of180", sessGrand18, "Grand", 18, null),
            ("Atmos-120of150", sessAtmos120, "Atmos", 120, null),
            ("Comfort-60of100", sessComfort60, "Comfort", 60, null),
            ("DEMO-04-OnlyVip-Lounge", sessDemo04OnlyVipLounge, "Lounge", 30, s => seatTypeNameById[s.SeatTypeId] != "VIP"),
            ("DEMO-05-OnlyStd-Comfort", sessDemo05OnlyStdComfort, "Comfort", 40, s => seatTypeNameById[s.SeatTypeId] != "Standard"),
            ("DEMO-06-NoAdj-Comfort", sessDemo06NoAdjacentComfort, "Comfort", 50, s => (s.Number % 2) == 1)
        };

        (Session Session, List<Seat> Seats) ClaimUpcoming(int cursor, int count, bool gold)
        {
            for (int offset = 0; offset < generalUpcomingSessions.Count; offset++)
            {
                Session candidate = generalUpcomingSessions[(cursor + offset) % generalUpcomingSessions.Count];
                string hall = sessionMetaById[candidate.Id.Value].HallName;
                if (TryClaimSeats(candidate, hall, count,
                    gold ? seat => seatTypeNameById[seat.SeatTypeId] is "VIP" or "Premium" : null, out var selected))
                    return (candidate, selected);
            }
            throw new InvalidOperationException("No eligible seats for the requested demo order.");
        }

        var futurePool = new List<int>(futureSizes);
        // Reserve a full BULK order before filling the concentrated sessions.
        if (!futurePool.Remove(4)) throw new InvalidOperationException("Missing BULK order size.");
        int futureIdx = 0;
        int TakeSizeFor(int remaining)
        {
            int idx = futurePool.FindIndex(sz => sz <= remaining);
            if (idx < 0) idx = futurePool.Count - 1;
            int val = futurePool[idx];
            futurePool.RemoveAt(idx);
            return val;
        }

        var cursors = new Dictionary<string, int>();
        Guid NextActiveCustomer(DateTime? at = null, string? tier = null)
        {
            // Skip `new` (index 0) and `cust-bday-no-prev` (index 28, S13 today #6: 0 prior purchases!)
            for (int n = 0; n < 99; n++)
            {
                var bucket = tier ?? "general";
                var cursor = cursors.GetValueOrDefault(bucket);
                cursors[bucket] = cursor + 1;
                var idx = 1 + (cursor % 99);
                if (controls.Contains(customerSpecs[idx].Key) || idx == 28 || (tier != null && customerSpecs[idx].TargetTier != tier) || at < refUtc.AddDays(-customerSpecs[idx].RegisteredDaysAgo)) continue;
                return customerIdsByKey[customerSpecs[idx].Key];
            }
            throw new InvalidOperationException("No eligible registered customer.");
        }

        foreach (var (label, sess, hallName, needed, filter) in concentratedTargets)
        {
            int rem = needed;
            while (rem > 0 && futurePool.Count > 0)
            {
                int sz = TakeSizeFor(rem);
                if (sz > rem) { futurePool.Add(sz); break; }
                if (!TryClaimSeats(sess, hallName, sz, filter, out var seats))
                {
                    futurePool.Add(sz);
                    break;
                }
                PlanOrder(
                    $"fut-{futureIdx++:000}", "paid_future", NextActiveCustomer(), sess, seats,
                    OrderStatus.Paid, TicketStatus.Valid, refUtc.AddHours(-4 - (futureIdx % 48)),
                    createPaymentAttempt: true);
                rem -= sz;
            }
            if (rem != 0) throw new InvalidOperationException($"Incomplete occupancy for {label}.");
            if (sess.Status != SessionStatus.SoldOut && label is "DEMO-02-Lounge-50of50" or "Classic-120of120")
                sess.MarkSoldOut();
        }

        // Remaining future Paid orders spread across generalUpcomingSessions (also ensuring DEMO-11..17!)
        futurePool.Insert(0, 4);
        int genUpCursor = 0;
        bool plannedDebtSpend = false;
        while (futurePool.Count > 0)
        {
            int sz = futurePool[0];
            futurePool.RemoveAt(0);
            int idxNow = futureIdx++;
            bool bulk = sz == 4 && !demoRegistry.ContainsKey("DEMO-15");
            bool goldOnly = sz == 2 && !demoRegistry.ContainsKey("DEMO-12");
            bool goldPoints = sz == 2 && !goldOnly && !demoRegistry.ContainsKey("DEMO-13");
            bool pointsOnly = sz == 2 && !goldOnly && !goldPoints && !demoRegistry.ContainsKey("DEMO-11");
            bool debtSpend = !plannedDebtSpend && !bulk && !goldOnly && !goldPoints && !pointsOnly && idxNow >= 310;
            plannedDebtSpend |= debtSpend;
            Guid buyerId = debtSpend ? customerIdsByKey["cust-debt"] : bulk ? customerIdsByKey["cust-bulk"]
                : goldOnly ? customerIdsByKey["cust-gold-used"]
                : goldPoints ? customerIdsByKey["cust-vip"]
                : pointsOnly ? customerIdsByKey["cust-silver"]
                : NextActiveCustomer();
            bool useGold = goldOnly || goldPoints;
            // Silver earns 162 + 200. PAY-04 holds 50 and DEMO-11 spends the rest above 250.
            int pts = debtSpend ? 50 : pointsOnly ? 62 : goldPoints ? 75 : 0;
            var (sess, seats) = ClaimUpcoming(genUpCursor++, sz, useGold);

            var res = PlanOrder(
                $"fut-{idxNow:000}", "paid_future", buyerId, sess, seats,
                OrderStatus.Paid, TicketStatus.Valid, refUtc.AddHours(-2 - (idxNow % 36)),
                pointsToUse: pts, applyGold: useGold, createPaymentAttempt: true);

            if (goldOnly)
                demoRegistry["DEMO-12"] = new { name = "Купівля з GOLD", account = "gold-used@demo.example", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Один квиток за базою Standard, квота UTC-місяця використана" };
            else if (goldPoints)
                demoRegistry["DEMO-13"] = new { name = "GOLD і бали", account = "vip@demo.example", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "GOLD перед балами за S4, грошова частина через імітатор" };
            else if (pointsOnly)
                demoRegistry["DEMO-11"] = new { name = "Оплата балами", account = "silver@demo.example", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Списання балів за FEFO та лімітом 50%" };
            else if (bulk)
                demoRegistry["DEMO-15"] = new { name = "Групове замовлення BULK", account = "bulk@demo.example", orderId = res.OrderId, sessionId = sess.Id.Value, ticketCount = sz, expected = "Замовлення >= 4 квитків дає +1 BULK після завершення показу" };
            else if (!demoRegistry.ContainsKey("DEMO-17"))
                demoRegistry["DEMO-17"] = new { name = "Два контролери сканують один квиток", account = "controller1@demo.example / controller2@demo.example", ticketId = Id(opts.Seed, $"s7:ticket:fut-{idxNow:000}:0"), scanAtUtc = sess.StartTime.AddMinutes(-5), orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Рівно один вхід підтверджено, другий отримує Ticket.Used/Ticket.Busy" };
        }

        // ---------------------------------------------------------------------
        // 7B. COMPLETED PAID ORDERS (650 orders / 1,450 tickets: 1,250 Used + 200 Valid unscanned!)
        // ---------------------------------------------------------------------
        var goldBuyers = new[] { "cust-vip", "cust-gold-pending", "cust-gold-review" };
        int goldCursor = 0;
        var pastSizes = ExpandSizes(186, 287, 80, 65, 26, 6);
        int usedRemaining = 1250;
        Guid? demo16Order1 = null;
        for (int i = 0; i < pastSizes.Count; i++)
        {
            int sz = pastSizes[i];
            var sess = endedSessions[i == 1 ? 0 : i % endedSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, sz, null, out var seats)) throw new InvalidOperationException("Missing completed seats.");

            int usedInOrder = 0;
            if (usedRemaining > 0)
            {
                // Make DEMO-19 have partially used tickets (1 Used + remaining Valid)
                if (!demoRegistry.ContainsKey("DEMO-19") && sz >= 2 && usedRemaining >= 1)
                {
                    usedInOrder = 1;
                }
                else
                {
                    usedInOrder = Math.Min(sz, usedRemaining);
                }
                usedRemaining -= usedInOrder;
            }

            // 50 cycles of 6 SILVER, 4 BRONZE and 3 GOLD customers.
            string tier = (i % 13) switch { < 6 => "SILVER", < 10 => "BRONZE", _ => "GOLD" };
            Guid buyer = i < 2 ? customerIdsByKey["cust-bulk"]
                : tier == "GOLD" ? customerIdsByKey[goldBuyers[goldCursor++ % goldBuyers.Length]]
                : NextActiveCustomer(meta.StartUtc.AddHours(-6), tier);
            var res = PlanOrder(
                $"past-{i:000}", "paid_completed", buyer, sess, seats,
                OrderStatus.Paid, TicketStatus.Valid, meta.StartUtc.AddHours(-6),
                createPaymentAttempt: true,
                usedTicketCount: usedInOrder);

            if (i == 0) { demo16Order1 = res.OrderId; }
            if (i == 1 && demo16Order1.HasValue)
                demoRegistry["DEMO-16"] = new { name = "Кілька покупок клієнта на один сеанс", account = "bulk@demo.example", sessionId = sess.Id.Value, orderIds = new[] { demo16Order1.Value, res.OrderId }, expected = "Рівно один кваліфікаційний візит на пару клієнт-сеанс (VAL-09)" };
            if (!demoRegistry.ContainsKey("DEMO-19") && sz >= 2 && usedInOrder == 1)
                demoRegistry["DEMO-19"] = new { name = "Частина квитків замовлення використана", account = "bulk@demo.example", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Звичайне повернення заборонене, Used не переходить назад у Valid" };
        }

        // ---------------------------------------------------------------------
        // 7C. PENDING RESERVATIONS (20 orders / 45 Reserved tickets) — includes DEMO-07 (`booking`)!
        // ---------------------------------------------------------------------
        var pendingSizes = ExpandSizes(3, 12, 3, 1, 1, 0);
        for (int i = 0; i < pendingSizes.Count; i++)
        {
            var sess = i == 0 ? temporaryLounge : generalUpcomingSessions[(i + 50) % generalUpcomingSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, pendingSizes[i], null, out var seats)) throw new InvalidOperationException("Missing pending seats.");
            Guid buyer = i == 0 ? customerIdsByKey["cust-booking"]
                       : i == 1 ? customerIdsByKey["cust-gold-reserved"]
                       : NextActiveCustomer();
            var res = PlanOrder(
                $"pend-{i:00}", "pending", buyer, sess, seats,
                OrderStatus.Pending, TicketStatus.Reserved, refUtc.AddMinutes(-5));
            if (i == 0)
                demoRegistry["DEMO-07"] = new { name = "Активне бронювання", account = "booking@demo.example", sessionStatus = sess.Status.ToString(), orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Order Pending + Ticket Reserved, місце зайняте до TTL" };
        }

        // ---------------------------------------------------------------------
        // 7D. PAY-01..05 (5 PaymentProcessing / 10 Reserved) & PAY-06..10 (5 PaymentOutcomeUnknown / 10 Reserved)
        // ---------------------------------------------------------------------
        var paySpecs = new (string Code, OrderStatus OrderSt, MockPaymentBehavior Behavior, string BuyerKey, bool UsePoints, bool UseGold, string Desc)[]
        {
            ("PAY-01", OrderStatus.PaymentProcessing, MockPaymentBehavior.Pending, "cust-bronze", false, false, "Очікування підтвердження банку"),
            ("PAY-02", OrderStatus.PaymentProcessing, MockPaymentBehavior.RequiresAction, "cust-silver", false, false, "Очікування 3D Secure"),
            ("PAY-03", OrderStatus.PaymentProcessing, MockPaymentBehavior.DelayedSuccess, "cust-035", false, false, "Затримка webhook"),
            ("PAY-04", OrderStatus.PaymentProcessing, MockPaymentBehavior.Pending, "cust-silver", true, false, "Змішана оплата з балами"),
            ("PAY-05", OrderStatus.PaymentProcessing, MockPaymentBehavior.RequiresAction, "cust-gold-pending", false, true, "GOLD і очікування автентифікації"),
            ("PAY-06", OrderStatus.PaymentOutcomeUnknown, MockPaymentBehavior.TimeoutAfterSuccess, "cust-037", false, false, "Втрата відповіді після списання, lookup підтвердить успіх"),
            ("PAY-07", OrderStatus.PaymentOutcomeUnknown, MockPaymentBehavior.TimeoutAfterDecline, "cust-038", false, false, "Втрата відповіді після відмови, lookup підтвердить відмову"),
            ("PAY-08", OrderStatus.PaymentOutcomeUnknown, MockPaymentBehavior.ProviderUnavailable, "cust-039", false, false, "Відновлення після недоступності провайдера"),
            ("PAY-09", OrderStatus.PaymentOutcomeUnknown, MockPaymentBehavior.ManualReview, "cust-gold-review", true, true, "Утримання GOLD і захист списаних балів до звірки"),
            ("PAY-10", OrderStatus.PaymentOutcomeUnknown, MockPaymentBehavior.ManualReview, "cust-040", false, false, "Потрібна ручна звірка")
        };

        for (int i = 0; i < paySpecs.Length; i++)
        {
            var ps = paySpecs[i];
            var (sess, seats) = ClaimUpcoming(i + 80, 2, ps.UseGold);
            var res = PlanOrder(
                ps.Code.ToLowerInvariant(), ps.OrderSt == OrderStatus.PaymentProcessing ? "payment_processing" : "payment_unknown",
                customerIdsByKey[ps.BuyerKey], sess, seats,
                ps.OrderSt, TicketStatus.Reserved, refUtc.AddMinutes(-8),
                pointsToUse: ps.UsePoints ? 50 : 0, applyGold: ps.UseGold,
                createPaymentAttempt: true, paymentBehavior: ps.Behavior,
                declineReasonCode: ps.Behavior == MockPaymentBehavior.TimeoutAfterDecline ? MockPaymentDeclineCodes.CardDeclined : null);

            payRegistry.Add(new
            {
                id = ps.Code,
                attemptId = Id(opts.Seed, $"s8:attempt:{ps.Code.ToLowerInvariant()}"),
                orderId = res.OrderId,
                sessionId = sess.Id.Value,
                account = customerSpecsByKey[ps.BuyerKey].Email,
                platformOrderStatus = ps.OrderSt.ToString(),
                simulatorBehavior = ps.Behavior.ToString(),
                cashAmount = res.CashPaid,
                pointsUsed = res.PointsUsed,
                goldReserved = ps.UseGold,
                description = ps.Desc
            });

            if (ps.Code == "PAY-09")
                demoRegistry["DEMO-18"] = new { name = "Невідома оплата з утриманням GOLD", account = "gold-review@demo.example", orderId = res.OrderId, payId = "PAY-09", expected = "GOLD і списані бали захищені до звірки" };
        }

        // ---------------------------------------------------------------------
        // 7E. EXPIRED (300 / 675 Released) & CANCELLED BEFORE PAYMENT (250 / 570 Released)
        // ---------------------------------------------------------------------
        var expiredSizes = ExpandSizes(83, 134, 38, 30, 12, 3);
        for (int i = 0; i < expiredSizes.Count; i++)
        {
            var sess = endedSessions[(i + 100) % endedSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, expiredSizes[i], null, out var seats))
                throw new InvalidOperationException("Insufficient seats for expired order.");
            var res = PlanOrder(
                $"exp-{i:000}", "expired", NextActiveCustomer(), sess, seats,
                OrderStatus.Expired, TicketStatus.Released, meta.StartUtc.AddHours(-12));
            if (i == 0)
                demoRegistry["DEMO-08"] = new { name = "Прострочене бронювання", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Order Expired, Ticket Released, місце вільне" };
        }

        var cancelPreSizes = ExpandSizes(65, 116, 31, 25, 10, 3);
        for (int i = 0; i < cancelPreSizes.Count; i++)
        {
            var sess = endedSessions[(i + 200) % endedSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, cancelPreSizes[i], null, out var seats))
                throw new InvalidOperationException("Insufficient seats for cancelPre order.");
            var res = PlanOrder(
                $"cpre-{i:000}", "cancelled_before_payment", NextActiveCustomer(), sess, seats,
                OrderStatus.Cancelled, TicketStatus.Released, meta.StartUtc.AddHours(-10));
            if (i == 0)
                demoRegistry["DEMO-09"] = new { name = "Скасування до оплати", orderId = res.OrderId, sessionId = sess.Id.Value, expected = "Order Cancelled, Ticket Released, 0 платіжних спроб" };
        }

        // ---------------------------------------------------------------------
        // 7F. REFUNDED AFTER PAYMENT (120 / 270 Refunded: 70 client / 30 cinema / 10 emergency / 10 support)
        // ---------------------------------------------------------------------
        var refundSizes = ExpandSizes(34, 52, 15, 13, 5, 1);
        for (int i = 0; i < refundSizes.Count; i++)
        {
            string reason = i < 70 ? "client_self_cancel"
                          : i < 100 ? "cinema_prestart_cancel"
                          : i < 110 ? "emergency_interruption"
                          : "admin_or_support_refund";
            bool isEmergency = reason == "emergency_interruption";
            var sess = reason is "cinema_prestart_cancel" or "emergency_interruption"
                ? cancelledSessions[isEmergency ? 15 + (i - 100) : (i - 70) % 15]
                : endedSessions[(i + 300) % endedSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, refundSizes[i], null, out var seats))
                throw new InvalidOperationException("Insufficient seats for a historical refund.");

            Guid buyer = i == 0 ? customerIdsByKey["cust-refund"] : NextActiveCustomer();
            int pts = i is >= 70 and < 95 ? 25 : 0;

            var res = PlanOrder(
                $"ref-{i:000}", "refunded", buyer, sess, seats,
                OrderStatus.Cancelled, TicketStatus.Refunded, meta.StartUtc.AddHours(-8),
                pointsToUse: pts,
                createPaymentAttempt: true, createRefund: true, refundReason: reason,
                markPartialUsedBeforeRefund: isEmergency);

            if (i == 70)
                demoRegistry["DEMO-20"] = new { name = "Скасований кінотеатром сеанс із поверненнями", sessionId = sess.Id.Value, sampleOrderId = res.OrderId, expected = "Масове повернення поза клієнтським лімітом часу, 0 винагород (VAL-08)" };
        }

        // ---------------------------------------------------------------------
        // 7G. FAILED PAYMENTS (100 / 220 Released — exact S8 decline code distribution: 35/20/10/10/10/10/5!)
        // ---------------------------------------------------------------------
        var failedSizes = ExpandSizes(35, 36, 13, 11, 4, 1);
        var declineCodes = new List<string>(100);
        for (int k = 0; k < 35; k++) declineCodes.Add(MockPaymentDeclineCodes.InsufficientFunds);
        for (int k = 0; k < 20; k++) declineCodes.Add(MockPaymentDeclineCodes.CardDeclined);
        for (int k = 0; k < 10; k++) declineCodes.Add(MockPaymentDeclineCodes.CardExpired);
        for (int k = 0; k < 10; k++) declineCodes.Add(MockPaymentDeclineCodes.LimitExceeded);
        for (int k = 0; k < 10; k++) declineCodes.Add(MockPaymentDeclineCodes.AuthenticationFailed);
        for (int k = 0; k < 10; k++) declineCodes.Add(MockPaymentDeclineCodes.PaymentCancelled);
        for (int k = 0; k < 5; k++) declineCodes.Add(MockPaymentDeclineCodes.PaymentRejected);

        for (int i = 0; i < failedSizes.Count; i++)
        {
            var sess = endedSessions[(i + 450) % endedSessions.Count];
            var meta = sessionMetaById[sess.Id.Value];
            if (!TryClaimSeats(sess, meta.HallName, failedSizes[i], null, out var seats))
                throw new InvalidOperationException("Insufficient seats for failed order.");
            PlanOrder(
                $"fail-{i:000}", "failed", NextActiveCustomer(), sess, seats,
                OrderStatus.Failed, TicketStatus.Released, meta.StartUtc.AddHours(-5),
                createPaymentAttempt: true, paymentBehavior: MockPaymentBehavior.Decline,
                declineReasonCode: declineCodes[i]);
        }

        await PlanHistoryAsync();
        var allIds = orderIds.Concat(historyIds).ToList();
        existingOrders = await db.Orders.AsNoTracking().Where(o => allIds.Contains(o.Id)).Select(o => o.Id).ToHashSetAsync(ct);
        foreach (var step in timeline.OrderBy(step => step.At))
            await step.Execute();
        await db.SaveChangesAsync(ct);

        // Complete remaining DEMO-01..06 & DEMO-14 registry entries!
        demoRegistry["DEMO-01"] = new { name = "Порожній зал", sessionId = sessDemo01EmptyClassic.Id.Value, hall = "Classic", occupancy = "0/120", expected = "120 доступних місць" };
        demoRegistry["DEMO-02"] = new { name = "Повністю розпроданий сеанс", sessionId = sessDemo02SoldOutLounge.Id.Value, hall = "Lounge", occupancy = "50/50", expected = "Status SoldOut, 0 доступних місць" };
        demoRegistry["DEMO-03"] = new { name = "Останнє вільне місце", sessionId = sessDemo03LastSeatGrand.Id.Value, hall = "Grand", occupancy = "179/180", expected = "Рівно 1 вільне місце" };
        demoRegistry["DEMO-04"] = new { name = "Вільні лише VIP", sessionId = sessDemo04OnlyVipLounge.Id.Value, hall = "Lounge", occupancy = "30/50", expected = "Всі 20 вільних місць мають категорію VIP" };
        demoRegistry["DEMO-05"] = new { name = "Вільні лише Standard", sessionId = sessDemo05OnlyStdComfort.Id.Value, hall = "Comfort", occupancy = "40/100", expected = "Всі 60 вільних місць мають категорію Standard" };
        demoRegistry["DEMO-06"] = new { name = "Немає двох сусідніх вільних місць", sessionId = sessDemo06NoAdjacentComfort.Id.Value, hall = "Comfort", occupancy = "50/100", expected = "Жодної сусідньої пари вільних місць в одному блоці ряду" };
        var control = sessionMetaById[mixedControlSessionId];
        var mixedSeats = new[] { "Standard", "Premium", "VIP", "VIP" }
            .Select((category, index) =>
            {
                var seat = hallSeatsByName[control.HallName].Where(s => seatTypeNameById[s.SeatTypeId] == category)
                    .ElementAt(index == 3 ? 1 : 0);
                var amount = priceCalculator.CalculateTicketPrice(pricing, seat.SeatTypeId, control.StartUtc,
                    control.Is3D ? "3D" : "2D", control.EventType, S3ReferenceCatalog.DefaultCinemaTimeZone);
                return new { seatId = seat.Id.Value, category, price = amount.TotalPrice };
            }).ToArray();
        var mixedGold = mixedSeats.Max(s => s.price) - mixedSeats[0].price;
        var mixedTotal = mixedSeats.Sum(s => s.price) - mixedGold;
        int mixedPoints = Math.Min(customers[customerIdsByKey["cust-mixed"]].TargetBalance ?? throw new InvalidOperationException("Missing mixed target."), (int)(mixedTotal / 2));
        demoRegistry["DEMO-14"] = new
        {
            seats = mixedSeats, goldDiscount = mixedGold, points = mixedPoints, cash = mixedTotal - mixedPoints,
            name = "Змішані категорії (контрольний сценарій S4 mixed)",
            account = "mixed@demo.example",
            sessionId = mixedControlSessionId,
            hall = "Grand",
            expected = "Суботня прем'єра 3D о 19:00: 1 700 − 170 (GOLD) − 600 (бали) = 930 грн -> 69 балів (без промо 46)"
        };

        // =====================================================================
        // 8. WRITE REGISTRY (ZERO SECRETS!) & LOYALTY REPLAY FACTS JSON
        // =====================================================================
        var protectedSessions = protectedUpcomingIds.Select(id => new EntityId<Session>(id)).ToArray();
        var activeSeats = await db.Tickets.AsNoTracking().IgnoreQueryFilters()
            .Where(t => protectedSessions.Contains(t.SessionId) &&
                (t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Reserved || t.TicketStatus == TicketStatus.Used))
            .Select(t => new { t.SessionId, t.SeatId }).ToListAsync(ct);
        var activeBySession = activeSeats.ToLookup(t => t.SessionId.Value, t => t.SeatId.Value);
        foreach (var id in protectedUpcomingIds)
        {
            var expected = usedSeatTracker.GetValueOrDefault(id) ?? [];
            if (activeBySession[id].Count() != expected.Count || !expected.SetEquals(activeBySession[id]))
                throw new InvalidOperationException($"Demo seat occupancy mismatch for session {id}.");
        }
        var freeComfort = hallSeatsByName["Comfort"]
            .Where(s => !usedSeatTracker[sessDemo06NoAdjacentComfort.Id.Value].Contains(s.Id.Value))
            .Select(s => (s.GridX, s.GridY)).ToHashSet();
        if (freeComfort.Any(s => freeComfort.Contains((s.GridX + 1, s.GridY))))
            throw new InvalidOperationException("Adjacent free seats remain in DEMO-06.");

        var (distributions, financials) = await DemoReconciliation.VerifyAsync(db, await simulator.ListSnapshotAsync(ct),
            orderIds, completedIds, customers, refUtc, ct);
        simulator.PublishSeedBatch();
        historySimulator.PublishSeedBatch();
        var appliedMigrations = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        var registryDoc = new
        {
            distributions, financials,
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            seed = opts.Seed,
            referenceTimeUtc = refUtc.ToString("O"),
            datasetVersion = "s1-s15-v1",
            platformLatestMigration = appliedMigrations.LastOrDefault(),
            cinemaId = cinema.Id.Value,
            mixedS4ControlSessionId = mixedControlSessionId,
            serviceAccounts = S6AccountSpec.ServiceAccounts.Select(s => new
            {
                key = s.Key,
                userId = serviceUserIds[s.Key],
                email = s.Email,
                role = s.Role,
                scopedToCinema = s.ScopedToCinema
            }),
            historySessionIds = historySessions.Select(s => s.Id.Value),
            historyOrderIds = historyIds.Select(id => id.Value),
            namedCustomers = customerSpecs.Where(c => controls.Contains(c.Key)).Select(c => new
            {
                key = c.Key,
                userId = customerIdsByKey[c.Key],
                email = c.Email,
                targetTier = c.TargetTier,
                targetBalance = c.TargetBalance,
                scenario = c.ScenarioSummary
            }),
            payScenarios = payRegistry,
            demoScenarios = demoRegistry.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value)
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opts.RegistryOutPath))!);
        await File.WriteAllTextAsync(opts.RegistryOutPath, JsonSerializer.Serialize(registryDoc, JsonOpts), ct);

        var demoCustomerIds = customerIdsByKey.Values.ToArray();
        var snapshots = await db.CustomerFactRevisions.AsNoTracking()
            .Where(r => demoCustomerIds.Contains(r.UserId) && r.Revision <= 2)
            .OrderBy(r => r.UserId).ThenBy(r => r.Revision)
            .Select(r => r.Snapshot)
            .ToListAsync(ct);
        var factsDoc = new
        {
            seed = opts.Seed,
            referenceTimeUtc = refUtc.ToString("O"),
            cinemaId = cinema.Id.Value,
            mixedS4ControlSessionId = mixedControlSessionId,
            serviceAccountIds = serviceUserIds.Values.ToList(),
            customers = customerFactsExport,
            customerEvents = snapshots.Select(snapshot => CustomerFactsEnvelope.FromJson(snapshot).Data).ToArray(),
            completedSessions = endedSessions.Select(s => new
            {
                sessionId = s.Id.Value,
                eventId = Id(opts.Seed, $"s5:comp:{sessionMetaById[s.Id.Value].Key}"),
                completedAtUtc = s.EndTime!.Value.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
                eventType = s.EventType
            }).ToList(),
            cancelledSessionIds = cancelledSessions.Select(s => s.Id.Value).ToList(),
            history = historyOrders,
            historySessions = historySessions.Select(s => new
            {
                sessionId = s.Id.Value,
                eventId = Id(opts.Seed, $"s5:comp:{sessionMetaById[s.Id.Value].Key}"),
                completedAtUtc = s.EndTime!.Value.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ")
            }),
            orders = exportedOrders,
            payScenarios = payRegistry
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opts.FactsOutPath))!);
        await File.WriteAllTextAsync(opts.FactsOutPath, JsonSerializer.Serialize(factsDoc, JsonOpts), ct);

        logger.LogInformation(
            "Platform demo seed complete: 50 movies, 5 halls, 600 seats, 1000 sessions, {Orders} orders, 100 customers + 5 service accounts.",
            ordersInsertedOrPresent);
    }

    /// <summary>
    /// S7 #20 (`demo:prepare-scenarios`): refreshes expired temporary scenarios (DEMO-07 active booking)
    /// without wiping history, mutating unrelated records, or extending still-active TTLs!
    /// </summary>
    public async Task<object> PrepareTemporaryScenariosAsync(DemoSeedOptions opts, CancellationToken ct)
    {
        if (string.Equals(opts.EnvironmentName, "Production", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Temporary demo scenarios are strictly forbidden in Production.");

        var bookingUserId = Id(opts.Seed, "s6:user:cust-booking");
        var seedOrderId = new EntityId<Order>(Id(opts.Seed, "s7:order:pend-00"));
        var seedOrder = await db.Orders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == seedOrderId && o.UserId == bookingUserId, ct)
            ?? throw new InvalidOperationException("DEMO-07 seed order is missing.");
        var nowUtc = DateTime.UtcNow;
        var session = await db.Sessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == seedOrder.SessionId, ct);
        if (session is null || !session.CanAcceptNewSales(nowUtc))
            throw new InvalidOperationException("DEMO-07 needs an open session. Check the seed reference time.");

        var seats = await db.Tickets.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.OrderId == seedOrderId)
            .Select(t => t.SeatId)
            .ToListAsync(ct);
        if (seats.Count == 0)
            throw new InvalidOperationException("DEMO-07 has no seed tickets.");

        // Only refresh the original scenario's seat group. Never expire a different booking.
        var pending = await db.Orders
            .FromSql($"SELECT * FROM orders WHERE user_id = {bookingUserId} AND session_id = {session.Id.Value} FOR UPDATE")
            .Where(o => o.Status == OrderStatus.Pending &&
                        db.Tickets.Any(t => t.OrderId == o.Id && seats.Contains(t.SeatId)))
            .SingleOrDefaultAsync(ct);
        if (pending is not null)
        {
            var tickets = await db.Tickets.IgnoreQueryFilters().Where(t => t.OrderId == pending.Id).ToListAsync(ct);
            if (pending.BookingDate > nowUtc || pending.GoldCheckoutState != GoldCheckoutState.None ||
                pending.GoldPaymentOutcomeUnknown || tickets.Count != seats.Count ||
                tickets.Any(t => t.TicketStatus != TicketStatus.Reserved || !seats.Contains(t.SeatId)))
                throw new InvalidOperationException("DEMO-07 reservation is not eligible for refresh.");

            if (pending.BookingDate > nowUtc.AddMinutes(-Cinema.Application.Common.Constants.OrderConstants.SeatLockDurationMinutes))
                return new { action = "reused_active", demo07OrderId = pending.Id.Value, sessionId = session.Id.Value, bookingDateUtc = pending.BookingDate };

            pending.MarkAsExpired();
            foreach (var ticket in tickets)
                ticket.ReleaseReservation(pending);
            await db.SaveChangesAsync(ct);
        }

        var reservations = new Cinema.Application.Services.OrderReservationService(db, new PriceCalculator());
        var result = await reservations.ReserveOrderAsync(bookingUserId, session.Id.Value, seats.Select(id => id.Value).ToList(), ct);
        if (result.IsFailure)
            throw new InvalidOperationException($"DEMO-07 reservation failed: {result.Error.Code}.");

        return new { action = "created_fresh", demo07OrderId = result.Value, sessionId = session.Id.Value, seatId = seats[0].Value };
    }
}
