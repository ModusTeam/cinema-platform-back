using Cinema.Application.Cinemas.Commands.CreateCinema;
using Cinema.Application.Cinemas.Queries.GetCinemas;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Models.Booking;
using Cinema.Application.Halls.Commands.CreateHall;
using Cinema.Application.Halls.Commands.UpdateHall;
using Cinema.Application.Seats.Commands.UpdateSeatStatus;
using Cinema.Application.Services;
using Cinema.Application.Sessions.Queries.GetSessionSeats;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Enums;
using Cinema.Domain.Common;
using Cinema.Domain.Constants;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Services;
using Cinema.Domain.Shared;
using Cinema.Infrastructure.Persistence;
using Cinema.OrdersTests;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Cinema.SchedulingTests;

public class S3CinemasAndAvailabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void S3_baseline_halls_and_aisle_layouts_match_exact_600_seat_distribution_without_dummy_aisles()
    {
        var layoutService = new SeatLayoutService();
        var standardId = EntityId<SeatType>.New();
        var premiumId = EntityId<SeatType>.New();
        var vipId = EntityId<SeatType>.New();

        EntityId<SeatType> ResolveType(string name) => name switch
        {
            "Standard" => standardId,
            "Premium" => premiumId,
            "VIP" => vipId,
            _ => throw new InvalidOperationException(name)
        };

        S3ReferenceCatalog.BaselineHalls.Should().HaveCount(5);

        int totalStandard = 0, totalPremium = 0, totalVip = 0, totalSeats = 0;

        foreach (var spec in S3ReferenceCatalog.BaselineHalls)
        {
            var hallId = EntityId<Hall>.New();
            var seats = layoutService.GenerateAisleLayout(
                spec.Rows,
                spec.BlockSizes,
                row => ResolveType(spec.RowCategories[row]),
                hallId);

            seats.Should().HaveCount(spec.Rows * spec.SeatsPerRow);
            seats.Count(s => s.SeatTypeId == standardId).Should().Be(spec.StandardCount);
            seats.Count(s => s.SeatTypeId == premiumId).Should().Be(spec.PremiumCount);
            seats.Count(s => s.SeatTypeId == vipId).Should().Be(spec.VipCount);

            // Verify sequential numbering 1..SeatsPerRow in every row and GridX skips for aisles
            foreach (var rowGroup in seats.GroupBy(s => s.GridY))
            {
                var ordered = rowGroup.OrderBy(s => s.GridX).ToList();
                ordered.Select(s => s.Number).Should().Equal(Enumerable.Range(1, spec.SeatsPerRow));
                int expectedMaxGridX = spec.SeatsPerRow + (spec.BlockSizes.Length - 1);
                ordered.Max(s => s.GridX).Should().Be(expectedMaxGridX);
            }

            if (spec.Name == "Classic")
                seats.Count(s => s.SeatTypeId == vipId).Should().Be(0);

            totalStandard += spec.StandardCount;
            totalPremium += spec.PremiumCount;
            totalVip += spec.VipCount;
            totalSeats += seats.Count;
        }

        totalSeats.Should().Be(600);
        totalStandard.Should().Be(382);
        totalPremium.Should().Be(145);
        totalVip.Should().Be(73);
    }

    [Fact]
    public void Seat_physical_status_rejects_obsolete_Reserved_state_and_honors_Maintenance()
    {
        var hallId = EntityId<Hall>.New();
        var seatTypeId = EntityId<SeatType>.New();

        var maintSeat = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Maintenance, hallId, seatTypeId);
        maintSeat.Status.Should().Be(SeatStatus.Maintenance);

#pragma warning disable CS0618
        Action createReserved = () => Seat.New(EntityId<Seat>.New(), "1", 2, 2, 1, SeatStatus.Reserved, hallId, seatTypeId);
        createReserved.Should().Throw<DomainException>();

        Action setReserved = () => maintSeat.SetStatus(SeatStatus.Reserved);
        setReserved.Should().Throw<DomainException>();

        var validator = new UpdateSeatStatusValidator();
        validator.Validate(new UpdateSeatStatusCommand(maintSeat.Id.Value, SeatStatus.Reserved)).IsValid.Should().BeFalse();
#pragma warning restore CS0618
        validator.Validate(new UpdateSeatStatusCommand(maintSeat.Id.Value, SeatStatus.Maintenance)).IsValid.Should().BeTrue();
        validator.Validate(new UpdateSeatStatusCommand(maintSeat.Id.Value, SeatStatus.Active)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Same_hall_name_is_allowed_across_different_cinemas_and_rejected_within_same_cinema()
    {
        await using var context = NewContext();
        var standard = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        context.SeatTypes.Add(standard);
        await context.SaveChangesAsync(Ct);

        var cinemaHandler = new CreateCinemaCommandHandler(context);
        var cinemaA = await cinemaHandler.Handle(new("Київ-Центр", "Київ", "вул. Хрещатик, 22", "Europe/Kyiv"), Ct);
        var cinemaB = await cinemaHandler.Handle(new("Львів-Форум", "Львів", "вул. Під Дубом, 7Б", "Europe/Kyiv"), Ct);
        cinemaA.IsSuccess.Should().BeTrue();
        cinemaB.IsSuccess.Should().BeTrue();

        var dupCinema = await cinemaHandler.Handle(new("Київ-Центр", "Київ", "Інша адреса", "Europe/Kyiv"), Ct);
        dupCinema.IsFailure.Should().BeTrue();
        dupCinema.Error.Code.Should().Be("Cinema.Duplicate");

        var cinemas = await new GetCinemasQueryHandler(context).Handle(new(), Ct);
        cinemas.Should().HaveCount(2);

        var hallHandler = new CreateHallCommandHandler(context, new SeatLayoutService());
        var grandA = await hallHandler.Handle(new("Grand", 2, 2, standard.Id.Value, [], CinemaId: cinemaA.Value), Ct);
        grandA.IsSuccess.Should().BeTrue();

        // Same hall name in Cinema B must succeed
        var grandB = await hallHandler.Handle(new("Grand", 2, 2, standard.Id.Value, [], CinemaId: cinemaB.Value), Ct);
        grandB.IsSuccess.Should().BeTrue();

        // Duplicate hall name in Cinema A must fail
        var dupGrandA = await hallHandler.Handle(new("Grand", 2, 2, standard.Id.Value, [], CinemaId: cinemaA.Value), Ct);
        dupGrandA.IsFailure.Should().BeTrue();
        dupGrandA.Error.Code.Should().Be("Hall.NameExists");

        // Renaming another hall in Cinema A to "Grand" must also fail
        var atmosA = await hallHandler.Handle(new("Atmos", 2, 2, standard.Id.Value, [], CinemaId: cinemaA.Value), Ct);
        atmosA.IsSuccess.Should().BeTrue();
        var renameConflict = await new UpdateHallCommandHandler(context)
            .Handle(new UpdateHallCommand(atmosA.Value, "Grand"), Ct);
        renameConflict.IsFailure.Should().BeTrue();
        renameConflict.Error.Code.Should().Be("Hall.NameExists");
    }

    [Fact]
    public async Task Hall_180_seats_with_2_maintenance_and_53_occupied_leaves_125_on_session_A_and_178_on_session_B()
    {
        await using var context = NewContext();
        var cinema = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22");
        var standard = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        var hall = Hall.Create(EntityId<Hall>.New(), "Grand", cinema.Id);
        var layout = new SeatLayoutService().GenerateAisleLayout(10, [5, 8, 5], _ => standard.Id, hall.Id);
        hall.ApplyLayout(layout);

        var movie = Movie.CreateManual("Фільм", "Опис", 120, 2026, MovieStatus.Active);
        var pricing = Pricing.New(EntityId<Pricing>.New(), "Standard");
        var startA = DateTime.UtcNow.AddDays(2);
        var startB = startA.AddHours(4);
        var sessionA = Session.Create(EntityId<Session>.New(), startA, startA.AddHours(2), movie.Id, hall.Id, pricing.Id);
        var sessionB = Session.Create(EntityId<Session>.New(), startB, startB.AddHours(2), movie.Id, hall.Id, pricing.Id);

        context.Cinemas.Add(cinema);
        context.SeatTypes.Add(standard);
        context.Halls.Add(hall);
        context.Movies.Add(movie);
        context.Pricings.Add(pricing);
        context.Sessions.AddRange(sessionA, sessionB);
        await context.SaveChangesAsync(Ct);

        // Move 2 seats to Maintenance via UpdateSeatStatusCommandHandler
        var seats = hall.Seats.OrderBy(s => s.GridY).ThenBy(s => s.GridX).ToList();
        var statusHandler = new UpdateSeatStatusCommandHandler(context);
        (await statusHandler.Handle(new(seats[0].Id.Value, SeatStatus.Maintenance), Ct)).IsSuccess.Should().BeTrue();
        (await statusHandler.Handle(new(seats[1].Id.Value, SeatStatus.Maintenance), Ct)).IsSuccess.Should().BeTrue();

        hall.PhysicalCapacity.Should().Be(180);
        hall.ServiceableCapacity.Should().Be(178);
        hall.TotalCapacity.Should().Be(178);

        // Occupy 53 distinct serviceable seats on Session A: 30 Sold (Valid/Used) + 15 Reserved + 8 Locked
        var serviceable = seats.Skip(2).ToList();
        serviceable.Should().HaveCount(178);

        for (int i = 0; i < 30; i++)
        {
            context.Tickets.Add(Ticket.New(
                EntityId<Ticket>.New(), 200m, i < 10 ? TicketStatus.Used : TicketStatus.Valid,
                EntityId<Order>.New(), sessionA.Id, serviceable[i].Id));
        }
        for (int i = 30; i < 45; i++)
        {
            context.Tickets.Add(Ticket.New(
                EntityId<Ticket>.New(), 200m, TicketStatus.Reserved,
                EntityId<Order>.New(), sessionA.Id, serviceable[i].Id));
        }
        await context.SaveChangesAsync(Ct);

        var lockedForSessionA = serviceable.Skip(45).Take(8).Select(s => s.Id.Value).ToHashSet();
        var seatLocking = Substitute.For<ISeatLockingService>();
        seatLocking.GetSeatLocksAsync(sessionA.Id.Value, Arg.Any<IEnumerable<Guid>>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IEnumerable<Guid>>()
                .Where(id => lockedForSessionA.Contains(id))
                .Select(id => new SeatLockState(id, false))
                .ToList());
        seatLocking.GetSeatLocksAsync(sessionB.Id.Value, Arg.Any<IEnumerable<Guid>>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns([]);

        var priceCalc = Substitute.For<IPriceCalculator>();
        priceCalc.CalculatePrice(Arg.Any<Pricing>(), standard.Id, Arg.Any<DateTime>()).Returns(200m);
        var typeProvider = Substitute.For<ISeatTypeProvider>();
        typeProvider.GetName(standard.Id).Returns("Standard");
        var currentUser = Substitute.For<ICurrentUserService>();
        currentUser.UserId.Returns(Guid.NewGuid());

        var queryHandler = new GetSessionSeatsQueryHandler(context, priceCalc, seatLocking, typeProvider, currentUser);

        // Session A: 180 physical, 2 maintenance, 178 serviceable, 53 occupied (30 sold + 15 reserved + 8 locked) => 125 available
        var vmA = (await queryHandler.Handle(new(sessionA.Id.Value), Ct)).Value;
        vmA.PhysicalCapacity.Should().Be(180);
        vmA.ServiceableCapacity.Should().Be(178);
        vmA.MaintenanceSeatCount.Should().Be(2);
        vmA.SoldSeatCount.Should().Be(30);
        vmA.ReservedSeatCount.Should().Be(15);
        vmA.LockedSeatCount.Should().Be(8);
        vmA.AvailableSeatCount.Should().Be(125);
        vmA.Seats.Should().HaveCount(178);
        vmA.Seats.Count(s => s.IsAvailable).Should().Be(125);

        // Session B (same hall, no tickets or locks): 178 available!
        var vmB = (await queryHandler.Handle(new(sessionB.Id.Value), Ct)).Value;
        vmB.PhysicalCapacity.Should().Be(180);
        vmB.ServiceableCapacity.Should().Be(178);
        vmB.MaintenanceSeatCount.Should().Be(2);
        vmB.AvailableSeatCount.Should().Be(178);
        vmB.SoldSeatCount.Should().Be(0);
        vmB.ReservedSeatCount.Should().Be(0);
        vmB.LockedSeatCount.Should().Be(0);

        // Seat with an active future ticket cannot be switched to Maintenance
        var conflictMaint = await statusHandler.Handle(new(serviceable[0].Id.Value, SeatStatus.Maintenance), Ct);
        conflictMaint.IsFailure.Should().BeTrue();
        conflictMaint.Error.Code.Should().Be("Seat.Conflict");
    }

    private static ApplicationDbContext NewContext() => new S3Context(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class S3Context(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}

public class S3CinemasPostgresTests(PostgresSchemaTemplate template) : IClassFixture<PostgresSchemaTemplate>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Postgres_enforces_cinema_scoped_hall_names_seat_uniqueness_and_per_session_reservations()
    {
        await using HallLayoutDatabase db = await HallLayoutDatabase.CreateAsync(template);
        Guid cinemaAId;
        Guid cinemaBId;
        Guid user1Id = Guid.NewGuid();
        Guid user2Id = Guid.NewGuid();
        Guid vipSeatId;
        Guid maintenanceSeatId;
        Guid sessionAId;
        Guid sessionBId;

        await using (ApplicationDbContext ctx = db.NewContext())
        {
            ctx.Users.AddRange(
                new User { Id = user1Id, UserName = "u1@demo.example", Email = "u1@demo.example", FirstName = "U1", LastName = "Test" },
                new User { Id = user2Id, UserName = "u2@demo.example", Email = "u2@demo.example", FirstName = "U2", LastName = "Test" });
            var cinemaA = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22");
            var cinemaB = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Одеса-Сіті", "Одеса", "вул. Дерибасівська, 1");
            cinemaAId = cinemaA.Id.Value;
            cinemaBId = cinemaB.Id.Value;
            ctx.Cinemas.AddRange(cinemaA, cinemaB);

            var vipType = SeatType.New(EntityId<SeatType>.New(), "VIP", null);
            ctx.SeatTypes.Add(vipType);

            var hallA = Hall.Create(EntityId<Hall>.New(), "Grand", cinemaA.Id);
            var hallB = Hall.Create(EntityId<Hall>.New(), "Grand", cinemaB.Id); // Same name, different cinema -> allowed!
            var seatsA = new SeatLayoutService().GenerateAisleLayout(2, [2, 2], r => r == 2 ? vipType.Id : db.Standard.Id, hallA.Id);
            hallA.ApplyLayout(seatsA);
            var seatsB = new SeatLayoutService().GenerateRectangularGrid(1, 2, hallB.Id, db.Standard.Id);
            hallB.ApplyLayout(seatsB);

            seatsA[0].SetStatus(SeatStatus.Maintenance);
            hallA.RefreshCapacities();
            maintenanceSeatId = seatsA[0].Id.Value;
            vipSeatId = seatsA.Last(s => s.SeatTypeId == vipType.Id).Id.Value;

            var startA = DateTime.UtcNow.AddDays(3);
            var startB = startA.AddHours(4);
            var sA = Session.Create(EntityId<Session>.New(), startA, startA.AddHours(2), db.Movie.Id, hallA.Id, db.Pricing.Id);
            var sB = Session.Create(EntityId<Session>.New(), startB, startB.AddHours(2), db.Movie.Id, hallA.Id, db.Pricing.Id);
            sessionAId = sA.Id.Value;
            sessionBId = sB.Id.Value;

            ctx.Halls.AddRange(hallA, hallB);
            ctx.Sessions.AddRange(sA, sB);
            await ctx.SaveChangesAsync(Ct);

            // Duplicate hall name inside SAME cinema must violate DB unique index ix_halls_cinema_id_name
            ctx.Halls.Add(Hall.Create(EntityId<Hall>.New(), "Grand", cinemaA.Id));
            Func<Task> dupHall = () => ctx.SaveChangesAsync(Ct);
            (await dupHall.Should().ThrowAsync<DbUpdateException>())
                .Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be("23505");
            ctx.ClearChangeTracker();

            // Duplicate (HallId, GridX, GridY) must violate DB unique index ix_seats_hall_id_grid_x_grid_y
            ctx.Seats.Add(Seat.New(EntityId<Seat>.New(), "99", 99, seatsA[0].GridX, seatsA[0].GridY, SeatStatus.Active, hallA.Id, db.Standard.Id));
            Func<Task> dupCoord = () => ctx.SaveChangesAsync(Ct);
            (await dupCoord.Should().ThrowAsync<DbUpdateException>())
                .Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be("23505");
        }

        // Reservation checks on PostgreSQL
        var priceCalc = Substitute.For<IPriceCalculator>();
        priceCalc.CalculatePrice(Arg.Any<Pricing>(), Arg.Any<EntityId<SeatType>>(), Arg.Any<DateTime>()).Returns(350m);

        // 1. Maintenance seat rejected by OrderReservationService
        await using (ApplicationDbContext ctx = db.NewContext())
        {
            var maintRes = await new OrderReservationService(ctx, priceCalc)
                .ReserveOrderAsync(user1Id, sessionAId, [maintenanceSeatId], Ct);
            maintRes.IsFailure.Should().BeTrue();
            maintRes.Error.Code.Should().Be("Order.SeatsNotActive");
        }

        // 2. Concurrent reservation of the SAME VIP seat on Session A: exactly 1 succeeds
        await using ApplicationDbContext c1 = db.NewContext();
        await using ApplicationDbContext c2 = db.NewContext();
        var t1 = new OrderReservationService(c1, priceCalc).ReserveOrderAsync(user1Id, sessionAId, [vipSeatId], Ct);
        var t2 = new OrderReservationService(c2, priceCalc).ReserveOrderAsync(user2Id, sessionAId, [vipSeatId], Ct);
        var results = await Task.WhenAll(t1, t2);
        results.Count(r => r.IsSuccess).Should().Be(1);
        results.Count(r => r.IsFailure).Should().Be(1);

        // 3. Same VIP seat on Session B succeeds independently and records SeatClassSnapshot = "VIP" (D4 + S3 #18)
        await using (ApplicationDbContext ctx = db.NewContext())
        {
            var resB = await new OrderReservationService(ctx, priceCalc)
                .ReserveOrderAsync(user1Id, sessionBId, [vipSeatId], Ct);
            resB.IsSuccess.Should().BeTrue();

            var tickets = await ctx.Tickets.AsNoTracking()
                .Where(t => t.SeatId == new EntityId<Seat>(vipSeatId))
                .ToListAsync(Ct);
            tickets.Should().HaveCount(2);
            tickets.Should().OnlyContain(t => t.SeatClassSnapshot == "VIP");
        }

        cinemaAId.Should().NotBe(cinemaBId);
    }
}
