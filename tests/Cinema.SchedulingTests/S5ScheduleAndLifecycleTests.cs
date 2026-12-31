using Cinema.Application.Common.Interfaces;
using Cinema.Application.Services;
using Cinema.Application.Sessions.Commands.CreateSession;
using Cinema.Application.Sessions.Commands.Lifecycle;
using Cinema.Application.Sessions.Commands.RescheduleSession;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Enums;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Interfaces;
using Cinema.Domain.Services;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using Cinema.OrdersTests;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Cinema.SchedulingTests;

public class S5ScheduleAndLifecycleUnitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S5_preShow_and_cleaning_defaults_calculate_exact_end_and_occupancy_boundaries()
    {
        await using var context = NewInMemory();
        var hall = Hall.Create(EntityId<Hall>.New(), "Grand");
        var movie = Movie.CreateManual("Епічний фільм", "Опис", 120, 2026, MovieStatus.Active);
        var pricing = Pricing.New(EntityId<Pricing>.New(), "S4");
        context.Halls.Add(hall);
        context.Movies.Add(movie);
        context.Pricings.Add(pricing);
        await context.SaveChangesAsync(Ct);

        var provider = Substitute.For<IMovieInfoProvider>();
        provider.GetDurationMinutesAsync(movie.Id, Arg.Any<CancellationToken>()).Returns(120);
        var handler = new CreateSessionCommandHandler(new SessionSchedulingService(context, provider), context);

        // 18:00 + 10 pre-show + 120 movie = 20:10 EndTime; + 15 cleaning = 20:25 OccupancyEndTime.
        var start = DateTime.UtcNow.Date.AddDays(5).AddHours(18);
        var created = await handler.Handle(new CreateSessionCommand(movie.Id.Value, hall.Id.Value, pricing.Id.Value, start), Ct);
        created.IsSuccess.Should().BeTrue();

        var session = await context.Sessions.SingleAsync(Ct);
        session.PreShowMinutes.Should().Be(10);
        session.CleaningMinutes.Should().Be(15);
        session.MovieDurationMinutes.Should().Be(120);
        session.EndTime.Should().Be(start.AddMinutes(130));          // 20:10
        session.OccupancyEndTime.Should().Be(start.AddMinutes(145)); // 20:25
        session.SalesOpenAt.Should().Be(start.AddDays(-14));

        // 20:24 overlaps cleaning window -> rejected; 20:25 exact boundary -> allowed!
        var overlap = await handler.Handle(new CreateSessionCommand(movie.Id.Value, hall.Id.Value, pricing.Id.Value, start.AddMinutes(144)), Ct);
        overlap.IsFailure.Should().BeTrue();

        var adjacent = await handler.Handle(new CreateSessionCommand(movie.Id.Value, hall.Id.Value, pricing.Id.Value, start.AddMinutes(145)), Ct);
        adjacent.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1, 15)]
    [InlineData(31, 15)]
    [InlineData(10, 4)]
    [InlineData(10, 61)]
    public void S5_timing_parameter_bounds_reject_out_of_range_values(int preShow, int cleaning)
    {
        Action act = () => Session.ValidateTimingParameters(preShow, cleaning);
        act.Should().Throw<DomainException>();
    }

    [Fact]
    public void S5_schedule_policy_validates_kyiv_operating_hours_overnight_carryover_and_dst()
    {
        var kyiv = S5SchedulePolicy.ResolveTimeZone("Europe/Kyiv");
        DateTime ToUtc(int y, int m, int d, int h, int min)
            => TimeZoneInfo.ConvertTimeToUtc(new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified), kyiv);

        // Monday (2026-06-01): 09:00..23:00 inclusive, 5-min step
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 1, 9, 0)).Should().BeTrue();
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 1, 23, 0)).Should().BeTrue();
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 1, 8, 55)).Should().BeFalse();
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 1, 23, 5)).Should().BeFalse();
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 1, 12, 3)).Should().BeFalse(); // not 5-min step

        // Friday late-night -> Saturday 00:30 allowed; Sunday 00:30 allowed (from Saturday); Monday 00:30 rejected (from Sunday)
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 6, 0, 30)).Should().BeTrue();  // Sat 00:30 (Fri night)
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 7, 0, 30)).Should().BeTrue();  // Sun 00:30 (Sat night)
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 8, 0, 30)).Should().BeFalse(); // Mon 00:30 (Sun night)
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 6, 8, 0)).Should().BeTrue();   // Sat 08:00
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 6, 7, 8, 0)).Should().BeTrue();   // Sun 08:00

        // DST transition day in Ukraine (2026-03-29 Sunday spring forward): 08:00 and 23:00 still valid
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 3, 29, 8, 0)).Should().BeTrue();
        S5SchedulePolicy.IsWithinOperatingWindow(ToUtc(2026, 3, 29, 23, 0)).Should().BeTrue();
    }

    [Fact]
    public async Task S5_sales_windows_coming_soon_presale_archived_rejection_and_manual_override()
    {
        await using var context = NewInMemory();
        var hall = Hall.Create(EntityId<Hall>.New(), "Classic");
        var comingSoon = Movie.CreateManual("Майбутня прем'єра", "Опис", 110, 2026, MovieStatus.ComingSoon);
        var archived = Movie.CreateManual("Архівний фільм", "Опис", 110, 2020, MovieStatus.Archived);
        var pricing = Pricing.New(EntityId<Pricing>.New(), "S4");
        context.Halls.Add(hall);
        context.Movies.AddRange(comingSoon, archived);
        context.Pricings.Add(pricing);
        await context.SaveChangesAsync(Ct);

        var provider = Substitute.For<IMovieInfoProvider>();
        provider.GetDurationMinutesAsync(Arg.Any<EntityId<Movie>>(), Arg.Any<CancellationToken>()).Returns(110);
        var handler = new CreateSessionCommandHandler(new SessionSchedulingService(context, provider), context);

        // Archived movie cannot open new ordinary sales
        var archivedRes = await handler.Handle(new CreateSessionCommand(archived.Id.Value, hall.Id.Value, pricing.Id.Value, DateTime.UtcNow.AddDays(5)), Ct);
        archivedRes.IsFailure.Should().BeTrue();
        archivedRes.Error.Code.Should().Be("Session.MovieArchived");

        // ComingSoon PREMIERE 40 days out -> SalesOpenAt = Start - 30d (not yet open!)
        var premiereStart = DateTime.UtcNow.AddDays(40);
        var premiereRes = await handler.Handle(new CreateSessionCommand(comingSoon.Id.Value, hall.Id.Value, pricing.Id.Value, premiereStart, EventType: "PREMIERE"), Ct);
        premiereRes.IsSuccess.Should().BeTrue();

        var session = await context.Sessions.SingleAsync(Ct);
        session.Status.Should().Be(SessionStatus.Scheduled);
        session.SalesOpenAt.Should().Be(premiereStart.AddDays(-30));
        session.CanAcceptNewSales(DateTime.UtcNow).Should().BeFalse();

        // Admin manually opens sales early
        session.ConfigureSalesWindow(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        session.Status.Should().Be(SessionStatus.OpenForSales);
        session.CanAcceptNewSales(DateTime.UtcNow).Should().BeTrue();
        session.CanAcceptNewSales(premiereStart).Should().BeFalse(); // exact StartTime boundary blocks sales
    }

    [Fact]
    public void S5_1_used_ticket_rejects_ordinary_refund_but_preserves_entry_proof_on_incident_refund()
    {
        var ticket = Ticket.New(
            EntityId<Ticket>.New(), 250m, TicketStatus.Valid,
            EntityId<Order>.New(), EntityId<Session>.New(), EntityId<Seat>.New());
        var scannedAt = new DateTime(2026, 6, 10, 15, 5, 0, DateTimeKind.Utc);
        ticket.MarkAsUsed(scannedAt);

        // Ordinary customer refund path remains strictly forbidden for Used tickets
        Action ordinary = () => ticket.MarkAsRefunded();
        ordinary.Should().Throw<DomainException>();

        // Cinema-initiated incident refund preserves entry proof without reverting Used -> Valid
        ticket.MarkAsRefundedForSessionIncident();
        ticket.TicketStatus.Should().Be(TicketStatus.Refunded);
        ticket.WasUsedBeforeRefund.Should().BeTrue();
        ticket.UsedAtUtc.Should().Be(scannedAt);
    }

    [Fact]
    public async Task Sales_changes_and_repeated_cancellation_preserve_one_incident_and_resume_refunds()
    {
        await using var db = NewInMemory();
        var now = DateTime.UtcNow;
        var session = Session.Create(EntityId<Session>.New(), now.AddDays(2), now.AddDays(2).AddHours(2),
            EntityId<Movie>.New(), EntityId<Hall>.New(), EntityId<Pricing>.New());
        db.Halls.Add(Hall.Create(session.HallId, "Grand"));
        db.Sessions.Add(session);
        await db.SaveChangesAsync(Ct);
        var id = session.Id.Value;
        var actor = Guid.NewGuid();
        var user = Substitute.For<ICurrentUserService>();
        user.UserId.Returns(actor);
        user.IsInRole("Admin").Returns(true);
        var audit = Substitute.For<IStaffAuditService>();
        var sales = new UpdateSessionSalesWindowCommandHandler(db, currentUser: user, audit: audit);
        var start = new StartSessionCommandHandler(db, currentUser: user);
        (await sales.Handle(new(id, session.StartTime), Ct)).IsFailure.Should().BeTrue();
        (await sales.Handle(new(id, now.AddMinutes(-1)), Ct)).IsSuccess.Should().BeTrue();
        (await start.Handle(new(id), Ct)).IsFailure.Should().BeTrue();
        (await sales.Handle(new(id, now.AddHours(1)), Ct)).IsSuccess.Should().BeTrue();
        db.ChangeTracker.Clear();
        (await db.Sessions.SingleAsync(Ct)).Status.Should().Be(SessionStatus.Scheduled);

        var refunds = Substitute.For<ISessionBulkRefundService>();
        var report = new SessionBulkRefundReport(id, 0, 0, 0, 0, [], new Dictionary<Guid, string>());
        refunds.ProcessCancelledSessionAsync(id, actor, Ct).Returns(report);
        var cancel = new CancelSessionWithBulkRefundCommandHandler(db, refunds, currentUser: user, audit: audit);
        for (var i = 0; i < 2; i++)
        {
            db.ChangeTracker.Clear();
            (await cancel.Handle(new(id, "Power outage"), Ct)).Value.Should().Be(report);
        }
        (await db.SessionIncidents.CountAsync(Ct)).Should().Be(1);
        (await db.Sessions.SingleAsync(Ct)).Status.Should().Be(SessionStatus.Cancelled);
        await refunds.Received(2).ProcessCancelledSessionAsync(id, actor, Ct);
        await audit.Received(1).RecordAsync(actor, "SESSION_CINEMA_CANCELLED", "Session", id.ToString(), Arg.Any<object>(), Ct);
        (await sales.Handle(new(id, now), Ct)).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Repeated_start_is_idempotent_and_started_session_cannot_be_cancelled()
    {
        await using var db = NewInMemory();
        var time = DateTime.UtcNow.AddHours(1);
        var session = Session.Create(EntityId<Session>.New(), time, time.AddHours(2),
            EntityId<Movie>.New(), EntityId<Hall>.New(), EntityId<Pricing>.New());
        db.Halls.Add(Hall.Create(session.HallId, "Grand"));
        db.Sessions.Add(session);
        await db.SaveChangesAsync(Ct);
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(time));
        var start = new StartSessionCommandHandler(db, clock);
        var id = session.Id.Value;
        (await start.Handle(new(id), Ct)).IsSuccess.Should().BeTrue();
        (await start.Handle(new(id), Ct)).IsSuccess.Should().BeTrue();
        var refunds = Substitute.For<ISessionBulkRefundService>();
        var cancel = new CancelSessionWithBulkRefundCommandHandler(db, refunds, clock);
        (await cancel.Handle(new(id, "Too late"), Ct)).IsFailure.Should().BeTrue();
        db.ChangeTracker.Clear();
        (await db.Sessions.SingleAsync(Ct)).Status.Should().Be(SessionStatus.InProgress);
        refunds.ReceivedCalls().Should().BeEmpty();
        (await db.SessionIncidents.CountAsync(Ct)).Should().Be(0);
    }

    private static ApplicationDbContext NewInMemory() => new S5InMemoryContext(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class S5InMemoryContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Movie>().Ignore(m => m.Embedding);
        }
    }
}

public class S5ScheduleAndIncidentsPostgresTests(PostgresSchemaTemplate template) : IClassFixture<PostgresSchemaTemplate>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Postgres_exclusion_constraint_blocks_overlap_allows_adjacent_and_ignores_cancelled()
    {
        await using HallLayoutDatabase db = await HallLayoutDatabase.CreateAsync(template);
        var start = DateTime.UtcNow.Date.AddDays(4).AddHours(18);
        var end = start.AddMinutes(130);          // 20:10
        var occupancyEnd = start.AddMinutes(145); // 20:25

        Guid firstId = Guid.NewGuid();
        await using (var ctx = db.NewContext())
        {
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                VALUES ({firstId},{start},{end},{occupancyEnd},1,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120)
                """, Ct);

            // Overlapping raw SQL insert in the same hall must be rejected by PostgreSQL btree_gist exclusion constraint (23P01)!
            Func<Task> overlap = () => ctx.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                VALUES ({Guid.NewGuid()},{start.AddMinutes(140)},{start.AddMinutes(260)},{start.AddMinutes(275)},1,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,110)
                """, Ct);
            var ex = await overlap.Should().ThrowAsync<PostgresException>();
            ex.Which.SqlState.Should().Be("23P01");
            ex.Which.ConstraintName.Should().Be("no_overlapping_sessions");

            // Exact adjacent start == previous occupancy_end_time succeeds!
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                VALUES ({Guid.NewGuid()},{occupancyEnd},{occupancyEnd.AddMinutes(130)},{occupancyEnd.AddMinutes(145)},1,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120)
                """, Ct);

            // Cancelled session (status = 3) releases the slot so a replacement session can occupy the same time range!
            await ctx.Database.ExecuteSqlInterpolatedAsync($"UPDATE sessions SET status = 3 WHERE id = {firstId}", Ct);
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                VALUES ({Guid.NewGuid()},{start},{end},{occupancyEnd},1,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120)
                """, Ct);
        }
    }

    [Fact]
    public async Task Interruption_halts_completion_validates_resume_overlap_and_emits_single_shifted_completion()
    {
        await using HallLayoutDatabase db = await HallLayoutDatabase.CreateAsync(template);
        var now = DateTime.UtcNow;
        var start = now.AddMinutes(-140);
        var origEnd = start.AddMinutes(130);          // already past now!
        var origOccEnd = origEnd.AddMinutes(15);      // +15m cleaning
        var nextStart = origOccEnd.AddMinutes(20);    // 20-minute buffer before next session

        Guid s1Id = Guid.NewGuid();
        Guid s2Id = Guid.NewGuid();
        await using (var seed = db.NewContext())
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                VALUES
                  ({s1Id},{start},{origEnd},{origOccEnd},5,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120),
                  ({s2Id},{nextStart},{nextStart.AddMinutes(130)},{nextStart.AddMinutes(145)},1,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120)
                """, Ct);
        }

        // Interrupt s1 while InProgress -> incident recorded, auto-completion strictly blocked even past origEnd!
        await using (var ctx = db.NewContext())
        {
            var interrupt = await new InterruptSessionCommandHandler(ctx).Handle(new(s1Id, "Air raid alert"), Ct);
            interrupt.IsSuccess.Should().BeTrue();
        }

        await using var sp = BuildCompletionServices(db);
        await using (var scope = sp.CreateAsyncScope())
        {
            var completedWhileInterrupted = await scope.ServiceProvider.GetRequiredService<SessionCompletionService>().CompleteAsync(s1Id, Ct);
            completedWhileInterrupted.Should().BeFalse();
        }

        // Resuming with +25m delay conflicts with next session (+20m buffer) -> rejected!
        await using (var ctx = db.NewContext())
        {
            var resumeConflict = await new ResumeSessionCommandHandler(ctx, new SessionSchedulingService(ctx, Substitute.For<IMovieInfoProvider>()))
                .Handle(new(s1Id, DelayMinutes: 25), Ct);
            resumeConflict.IsFailure.Should().BeTrue();
        }

        // Resuming with +5m delay fits cleanly -> EndTime shifted by +5m, incident resolved as RESUMED!
        await using (var ctx = db.NewContext())
        {
            var resumeOk = await new ResumeSessionCommandHandler(ctx, new SessionSchedulingService(ctx, Substitute.For<IMovieInfoProvider>()))
                .Handle(new(s1Id, DelayMinutes: 5, Note: "Power restored"), Ct);
            resumeOk.IsSuccess.Should().BeTrue();
        }

        // Now complete -> emits exactly ONE SessionCompleted fact with shifted completedAtUtc!
        await using (var scope = sp.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<SessionCompletionService>().CompleteAsync(s1Id, Ct)).Should().BeTrue();
            (await scope.ServiceProvider.GetRequiredService<SessionCompletionService>().CompleteAsync(s1Id, Ct)).Should().BeFalse();
        }

        await using var verify = db.NewContext();
        var fact = await verify.Set<SessionCompletionFact>().SingleAsync(Ct);
        fact.SessionId.Value.Should().Be(s1Id);
        fact.CompletedAtUtc.Should().BeCloseTo(origEnd.AddMinutes(5), TimeSpan.FromSeconds(1));
        var incident = await verify.SessionIncidents.SingleAsync(Ct);
        incident.Resolution.Should().Be(SessionIncidentResolutions.Resumed);
    }

    [Fact]
    public async Task Emergency_cancellation_bulk_refund_handles_used_tickets_unknown_payments_partial_failures_and_idempotency()
    {
        await using HallLayoutDatabase db = await HallLayoutDatabase.CreateAsync(template);
        var tempDir = Path.Combine(Path.GetTempPath(), $"s5-bulk-{Guid.NewGuid():N}");
        try
        {
            var simulator = new MockPaymentProvider(
                Options.Create(new PaymentProviderOptions { Provider = "Mock", MockStatePath = Path.Combine(tempDir, "state.json") }),
                NullLogger<MockPaymentProvider>.Instance);
            var loyalty = Substitute.For<ILoyaltyService>();
            loyalty.RefundPointsAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((true, ""));
            loyalty.RollbackGoldUpgradeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns((true, ""));

            var seatType = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
            var seat1 = Seat.New(EntityId<Seat>.New(), "Z", 1, 1, 99, SeatStatus.Active, db.Hall.Id, seatType.Id);
            var seat2 = Seat.New(EntityId<Seat>.New(), "Z", 2, 2, 99, SeatStatus.Active, db.Hall.Id, seatType.Id);
            var seat3 = Seat.New(EntityId<Seat>.New(), "Z", 3, 3, 99, SeatStatus.Active, db.Hall.Id, seatType.Id);
            var seat4 = Seat.New(EntityId<Seat>.New(), "Z", 4, 4, 99, SeatStatus.Active, db.Hall.Id, seatType.Id);
            var seat5 = Seat.New(EntityId<Seat>.New(), "Z", 5, 5, 99, SeatStatus.Active, db.Hall.Id, seatType.Id);

            // Seed two real mock payments so PaidOrderCancellation can refund them via D2
            var pay1 = await simulator.CreatePaymentAsync(new(Guid.NewGuid(), "s5-pay-1", 400m, "UAH", "tok"), Ct);
            var pay2 = await simulator.CreatePaymentAsync(new(Guid.NewGuid(), "s5-pay-2", 200m, "UAH", "tok"), Ct);

            var sessionId = Guid.NewGuid();
            var start = DateTime.UtcNow.AddMinutes(-20);
            var end = start.AddMinutes(130);
            var occEnd = end.AddMinutes(15);

            var user1 = new User { Id = Guid.NewGuid(), UserName = "u1@demo.example", Email = "u1@demo.example", FirstName = "U1", LastName = "T" };
            var order1 = Order.New(EntityId<Order>.New(), 400m, user1.Id, new EntityId<Session>(sessionId));
            order1.MarkAsPaid(pay1.ProviderPaymentId!, "UAH");
            var t1Valid = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, order1.Id, new EntityId<Session>(sessionId), seat1.Id);
            var t1Used = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, order1.Id, new EntityId<Session>(sessionId), seat2.Id);
            var usedAt = DateTime.UtcNow.AddMinutes(-15);
            t1Used.MarkAsUsed(usedAt);

            var order2 = Order.New(EntityId<Order>.New(), 200m, user1.Id, new EntityId<Session>(sessionId));
            order2.MarkAsPaid(pay2.ProviderPaymentId!, "UAH");
            var t2Valid = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, order2.Id, new EntityId<Session>(sessionId), seat3.Id);

            var order3Pending = Order.New(EntityId<Order>.New(), 200m, user1.Id, new EntityId<Session>(sessionId));
            var t3Reserved = Ticket.Reserve(EntityId<Ticket>.New(), 200m, order3Pending.Id, new EntityId<Session>(sessionId), seat4.Id);

            var order4Unknown = Order.New(EntityId<Order>.New(), 200m, user1.Id, new EntityId<Session>(sessionId));
            order4Unknown.StartPayment();
            order4Unknown.MarkPaymentOutcomeUnknown();
            var t4Reserved = Ticket.Reserve(EntityId<Ticket>.New(), 200m, order4Unknown.Id, new EntityId<Session>(sessionId), seat5.Id);

            await using (var seed = db.NewContext())
            {
                await seed.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id,is_loyalty_payment_allowed,event_type,pre_show_minutes,cleaning_minutes,movie_duration_minutes)
                    VALUES ({sessionId},{start},{end},{occEnd},6,{db.Movie.Id.Value},{db.Hall.Id.Value},{db.Pricing.Id.Value},true,'STANDARD',10,15,120)
                    """, Ct);
                seed.SeatTypes.Add(seatType);
                seed.Seats.AddRange(seat1, seat2, seat3, seat4, seat5);
                seed.Users.Add(user1);
                seed.Orders.AddRange(order1, order2, order3Pending, order4Unknown);
                seed.Tickets.AddRange(t1Valid, t1Used, t2Valid, t3Reserved, t4Reserved);
                await seed.SaveChangesAsync(Ct);
            }

            // Build DI services with real PaidOrderCancellation + SessionBulkRefundService
            var sc = new ServiceCollection();
            sc.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(db.ConnectionString, pg => { pg.UseVector(); }).UseSnakeCaseNamingConvention());
            sc.AddScoped<IApplicationDbContext>(p => p.GetRequiredService<ApplicationDbContext>());
            sc.AddSingleton<IPaymentProviderAdapter>(simulator);
            sc.AddSingleton(loyalty);
            sc.AddScoped<IPaidOrderCancellation, PaidOrderCancellation>();
            sc.AddScoped<ISessionBulkRefundService, SessionBulkRefundService>();
            sc.AddMassTransit(x =>
            {
                x.AddEntityFrameworkOutbox<ApplicationDbContext>(o => { o.UsePostgres(); o.UseBusOutbox(); });
                x.UsingInMemory((context, cfg) => cfg.ConfigureEndpoints(context));
            });
            sc.AddScoped<SessionCompletionService>();
            await using var provider = sc.BuildServiceProvider();

            var adminId = Guid.NewGuid();
            await using (var scope = provider.CreateAsyncScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var bulk = scope.ServiceProvider.GetRequiredService<ISessionBulkRefundService>();
                var currentUser = Substitute.For<ICurrentUserService>();
                currentUser.UserId.Returns(adminId);
                currentUser.IsInRole("Admin").Returns(true);

                var res = await new FinalizeInterruptedSessionCommandHandler(ctx, bulk, currentUser: currentUser)
                    .Handle(new(sessionId, "Projector failure"), Ct);

                res.IsSuccess.Should().BeTrue();
                res.Value.PaidRefunded.Should().Be(2);
                res.Value.PendingCancelled.Should().Be(1);
                res.Value.ReconciliationRequiredOrderIds.Should().ContainSingle(id => id == order4Unknown.Id.Value);
                res.Value.FailedOrders.Should().BeEmpty();
            }

            // Re-running bulk refund is strictly idempotent: 0 new refunds, already terminal!
            await using (var scope = provider.CreateAsyncScope())
            {
                var bulk = scope.ServiceProvider.GetRequiredService<ISessionBulkRefundService>();
                var rerun = await bulk.ProcessCancelledSessionAsync(sessionId, adminId, Ct);
                rerun.PaidRefunded.Should().Be(0);
                rerun.PendingCancelled.Should().Be(0);
                rerun.AlreadyTerminal.Should().Be(3);
                rerun.ReconciliationRequiredOrderIds.Should().ContainSingle(id => id == order4Unknown.Id.Value);

                // Cancelled session MUST NEVER emit SessionCompleted!
                (await scope.ServiceProvider.GetRequiredService<SessionCompletionService>().CompleteAsync(sessionId, Ct)).Should().BeFalse();
            }

            await using var verify = db.NewContext();
            var usedTicketAfter = await verify.Tickets.IgnoreQueryFilters().SingleAsync(t => t.Id == t1Used.Id, Ct);
            usedTicketAfter.TicketStatus.Should().Be(TicketStatus.Refunded);
            usedTicketAfter.WasUsedBeforeRefund.Should().BeTrue();
            usedTicketAfter.UsedAtUtc.Should().NotBeNull();

            var pendingTicketAfter = await verify.Tickets.IgnoreQueryFilters().SingleAsync(t => t.Id == t3Reserved.Id, Ct);
            pendingTicketAfter.TicketStatus.Should().Be(TicketStatus.Released);

            var snap = await simulator.ListSnapshotAsync(Ct);
            snap.Refunds.Should().HaveCount(2);
            (await verify.Set<SessionCompletionFact>().CountAsync(Ct)).Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static ServiceProvider BuildCompletionServices(HallLayoutDatabase db)
    {
        var sc = new ServiceCollection();
        sc.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(db.ConnectionString, pg => { pg.UseVector(); }).UseSnakeCaseNamingConvention());
        sc.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<ApplicationDbContext>(o => { o.UsePostgres(); o.UseBusOutbox(); });
            x.UsingInMemory((context, cfg) => cfg.ConfigureEndpoints(context));
        });
        sc.AddScoped<SessionCompletionService>();
        return sc.BuildServiceProvider();
    }
}
