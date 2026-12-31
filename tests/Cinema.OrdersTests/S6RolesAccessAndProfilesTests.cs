using Cinema.Application.Account.Queries.GetLoyaltyTransactions;
using Cinema.Application.Account.Queries.GetLoyaltyProfile;
using Cinema.Application.Account.Queries.GetProfile;
using Cinema.Application.AdminLoyalty.Commands;
using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Halls.Commands.CreateHall;
using Cinema.Application.Orders.Commands.CancelOrder;
using Cinema.Application.Orders.Queries.GetUserOrders;
using Cinema.Catalog.Domain.Entities;
using Cinema.Catalog.Domain.Enums;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Services;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class S6RolesAccessAndProfilesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cinema_scoping_allows_assigned_cinema_and_denies_other_cinema_for_manager_and_controller()
    {
        await using var context = NewContext();
        var cinemaA = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22");
        var cinemaB = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Львів-Форум", "Львів", "вул. Під Дубом, 7Б");
        var std = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        var hallA = Hall.Create(EntityId<Hall>.New(), "Grand", cinemaA.Id);
        var hallB = Hall.Create(EntityId<Hall>.New(), "Grand", cinemaB.Id);
        var seatA = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Active, hallA.Id, std.Id);
        var seatB = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Active, hallB.Id, std.Id);
        hallA.ApplyLayout([seatA]);
        hallB.ApplyLayout([seatB]);

        var movie = Movie.CreateManual("Фільм", "Опис", 100, 2026, MovieStatus.Active);
        var pricing = Pricing.New(EntityId<Pricing>.New(), "Standard");
        var todayUtc = DateTime.UtcNow.Date.AddHours(18);
        if (todayUtc <= DateTime.UtcNow) todayUtc = DateTime.UtcNow.AddMinutes(30);
        var sessionA = Session.Create(EntityId<Session>.New(), todayUtc, todayUtc.AddHours(2), movie.Id, hallA.Id, pricing.Id);
        var sessionB = Session.Create(EntityId<Session>.New(), todayUtc, todayUtc.AddHours(2), movie.Id, hallB.Id, pricing.Id);

        var customerId = Guid.NewGuid();
        var orderA = Order.New(EntityId<Order>.New(), 200m, customerId, sessionA.Id);
        orderA.MarkAsPaid("tx-a", "UAH");
        var orderB = Order.New(EntityId<Order>.New(), 200m, customerId, sessionB.Id);
        orderB.MarkAsPaid("tx-b", "UAH");
        var ticketA = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, orderA.Id, sessionA.Id, seatA.Id);
        var ticketB = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, orderB.Id, sessionB.Id, seatB.Id);

        var managerId = Guid.NewGuid();
        var controllerId = Guid.NewGuid();
        context.Cinemas.AddRange(cinemaA, cinemaB);
        context.SeatTypes.Add(std);
        context.Halls.AddRange(hallA, hallB);
        context.Movies.Add(movie);
        context.Pricings.Add(pricing);
        context.Sessions.AddRange(sessionA, sessionB);
        context.Orders.AddRange(orderA, orderB);
        context.Tickets.AddRange(ticketA, ticketB);
        context.UserCinemaAssignments.AddRange(
            UserCinemaAssignment.Create(managerId, cinemaA.Id),
            UserCinemaAssignment.Create(controllerId, cinemaA.Id));
        await context.SaveChangesAsync(Ct);

        var cinemaAccess = new CinemaAccessService(context);

        // Manager assigned to Cinema A: allowed to create hall in A, denied in B
        var mgrUser = Substitute.For<ICurrentUserService>();
        mgrUser.UserId.Returns(managerId);
        mgrUser.IsInRole(Roles.Manager).Returns(true);
        var createHallHandler = new CreateHallCommandHandler(context, new SeatLayoutService(), mgrUser, cinemaAccess);

        var okHallA = await createHallHandler.Handle(new("Atmos", 2, 2, std.Id.Value, [], CinemaId: cinemaA.Id.Value), Ct);
        okHallA.IsSuccess.Should().BeTrue();
        var deniedHallB = await createHallHandler.Handle(new("Atmos", 2, 2, std.Id.Value, [], CinemaId: cinemaB.Id.Value), Ct);
        deniedHallB.IsFailure.Should().BeTrue();
        deniedHallB.Error.Code.Should().Be("Auth.ForbiddenCinema");

        // Controller assigned to Cinema A: denied scanning Cinema B ticket, allowed scanning Cinema A ticket
        var ctrlUser = Substitute.For<ICurrentUserService>();
        ctrlUser.UserId.Returns(controllerId);
        ctrlUser.IsInRole(Roles.Controller).Returns(true);
        var validateHandler = new ValidateTicketCommandHandler(context, TimeProvider.System, ctrlUser, cinemaAccess);

        var deniedScanB = await validateHandler.Handle(new ValidateTicketCommand(ticketB.Id.Value), Ct);
        deniedScanB.IsFailure.Should().BeTrue();
        deniedScanB.Error.Code.Should().Be("Auth.ForbiddenCinema");

        var okScanA = await validateHandler.Handle(new ValidateTicketCommand(ticketA.Id.Value), Ct);
        okScanA.IsSuccess.Should().BeTrue();

        // Manager viewing customer orders sees ONLY Cinema A orders
        var mgrOrders = await new GetUserOrdersQueryHandler(context, mgrUser, cinemaAccess)
            .Handle(new GetUserOrdersQuery(customerId), Ct);
        mgrOrders.IsSuccess.Should().BeTrue();
        mgrOrders.Value.Should().ContainSingle(o => o.Id == orderA.Id.Value);
    }

    [Fact]
    public async Task Pure_service_account_visiting_profile_or_loyalty_never_calls_loyalty_service_and_creates_no_profile()
    {
        var staffId = Guid.NewGuid();
        var currentUser = Substitute.For<ICurrentUserService>();
        currentUser.UserId.Returns(staffId);
        currentUser.IsInRole(Roles.Support).Returns(true);
        currentUser.IsInRole(Roles.User).Returns(false);

        var loyalty = Substitute.For<ILoyaltyService>();
        var store = Substitute.For<IUserStore<User>>();
        var userManager = Substitute.For<UserManager<User>>(store, null!, null!, null!, null!, null!, null!, null!, null!);
        var staffUser = new User { Id = staffId, Email = "support@demo.example", FirstName = "Support", LastName = "Agent" };
        userManager.FindByIdAsync(staffId.ToString()).Returns(staffUser);
        userManager.GetRolesAsync(staffUser).Returns([Roles.Support]);

        var profileRes = await new GetProfileQueryHandler(currentUser, loyalty, userManager).Handle(new GetProfileQuery(), Ct);
        profileRes.IsSuccess.Should().BeTrue();
        profileRes.Value.LoyaltyTier.Should().Be("NONE");
        profileRes.Value.LoyaltyPoints.Should().Be(0);

        var loyaltyProfileRes = await new GetLoyaltyProfileQueryHandler(loyalty, currentUser).Handle(new GetLoyaltyProfileQuery(), Ct);
        loyaltyProfileRes.IsFailure.Should().BeTrue();
        loyaltyProfileRes.Error.Code.Should().Be("Loyalty.StaffAccountNoProfile");

        await loyalty.DidNotReceiveWithAnyArgs().GetUserLoyaltyProfileAsync(default, default);
    }

    [Fact]
    public async Task Staff_audit_records_points_adjustments_and_demo_initializer_blocks_production_seeding()
    {
        await using var context = NewContext();
        var audit = new StaffAuditService(context);
        var adminLoyalty = Substitute.For<IAdminLoyaltyService>();
        var targetUserId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        adminLoyalty.ModifyPointsAsync(targetUserId, adminId.ToString(), 50, "S6 audit test", Arg.Any<CancellationToken>(), "op-1")
            .Returns(new AdminModifyPointsDto(targetUserId, "SILVER", 250, true));

        var handler = new ModifyUserPointsCommandHandler(adminLoyalty, audit);
        await handler.Handle(new ModifyUserPointsCommand(targetUserId, adminId.ToString(), 50, "S6 audit test", "op-1"), Ct);

        var log = await context.StaffAuditLogs.SingleAsync(Ct);
        log.ActorUserId.Should().Be(adminId);
        log.Action.Should().Be("LOYALTY_POINTS_ADJUSTED");
        log.TargetEntityId.Should().Be(targetUserId.ToString());

        // S6 #23: Production environment must NEVER seed demo accounts or demo movies/halls
        var prodEnv = Substitute.For<IHostEnvironment>();
        prodEnv.EnvironmentName.Returns(Environments.Production);
        var roleStore = Substitute.For<IRoleStore<IdentityRole<Guid>>>();
        var roleManager = Substitute.For<RoleManager<IdentityRole<Guid>>>(roleStore, null!, null!, null!, null!);
        roleManager.RoleExistsAsync(Arg.Any<string>()).Returns(true);
        var userStore = Substitute.For<IUserStore<User>>();
        var userManager = Substitute.For<UserManager<User>>(userStore, null!, null!, null!, null!, null!, null!, null!, null!);

        var initializer = new ApplicationDbContextInitializer(
            NullLogger<ApplicationDbContextInitializer>.Instance,
            context, userManager, roleManager, null!, prodEnv);
        await initializer.TrySeedAsync();

        await userManager.DidNotReceiveWithAnyArgs().FindByEmailAsync(default!);
        (await context.Movies.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task History_resolves_only_owned_movie_titles_and_preserves_expiry()
    {
        await using var db = NewContext();
        var movie = Movie.CreateManual("Фільм", "Опис", 100, 2026, MovieStatus.Active);
        var start = DateTime.UtcNow.AddDays(1);
        var hall = Hall.Create(EntityId<Hall>.New(), "Grand");
        db.Halls.Add(hall);
        var session = Session.Create(EntityId<Session>.New(), start, start.AddHours(2), movie.Id,
            hall.Id, EntityId<Pricing>.New(), true);
        var user = Guid.NewGuid();
        var own = Order.New(EntityId<Order>.New(), 200m, user, session.Id);
        var other = Order.New(EntityId<Order>.New(), 200m, Guid.NewGuid(), session.Id);
        db.Movies.Add(movie);
        db.Sessions.Add(session);
        db.Orders.AddRange(own, other);
        await db.SaveChangesAsync(Ct);
        var current = Substitute.For<ICurrentUserService>();
        current.UserId.Returns(user);
        var service = Substitute.For<ILoyaltyService>();
        const string expiry = "2027-12-01T12:00:00Z";
        var row = new LoyaltyTransactionDto("1", "EARN_TICKET", 6, 6, own.Id.Value.ToString(),
            "За квитки", "2026-12-01T12:00:00Z", expiry);
        service.GetUserTransactionHistoryAsync(user, 20, 0, Ct).Returns(new LoyaltyTransactionHistoryDto(
            [row, row with { Id = "2", OrderId = other.Id.Value.ToString() }], 2));
        var result = await new GetLoyaltyTransactionsQueryHandler(service, current, db)
            .Handle(new GetLoyaltyTransactionsQuery(), Ct);
        var items = result.Value.Transactions.ToArray();
        items[0].MovieTitle.Should().Be(movie.Title);
        items[0].ExpiresAt.Should().Be(expiry);
        items[1].MovieTitle.Should().BeNull();
        items[1].OrderId.Should().BeNull();
    }

    [Theory]
    [InlineData("bad-id")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Audited_commands_reject_an_invalid_actor_before_writing(string actor)
    {
        await using var db = NewContext();
        var admin = Substitute.For<IAdminLoyaltyService>();
        var audit = Substitute.For<IStaffAuditService>();
        var points = new ModifyUserPointsCommandHandler(admin, audit);
        var gold = new CompensateGoldLossCommandHandler(db, admin, audit);
        await Assert.ThrowsAsync<ArgumentException>(() => points.Handle(new(Guid.NewGuid(), actor, 25, "repair"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => gold.Handle(new("key", Guid.NewGuid(), Guid.NewGuid(), actor, 25, "loss"), Ct));
        admin.ReceivedCalls().Should().BeEmpty();
        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Staff_assignments_validate_all_targets_before_replacing_access_and_audit_the_actor()
    {
        await using var db = NewContext();
        var venue = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Arena", "Kyiv", "Central 10");
        db.Cinemas.Add(venue);
        await db.SaveChangesAsync(Ct);
        var user = new User { Id = Guid.NewGuid() };
        var actor = Guid.NewGuid();
        var current = Substitute.For<ICurrentUserService>();
        current.UserId.Returns(actor);
        var audit = Substitute.For<IStaffAuditService>();
        var users = Substitute.For<UserManager<User>>(Substitute.For<IUserStore<User>>(), null!, null!, null!, null!, null!, null!, null!, null!);
        var roles = Substitute.For<RoleManager<IdentityRole<Guid>>>(Substitute.For<IRoleStore<IdentityRole<Guid>>>(), null!, null!, null!, null!);
        var service = new UserService(users, roles, db, audit, current);
        users.FindByIdAsync(user.Id.ToString()).Returns(user);
        users.GetRolesAsync(user).Returns(new List<string> { "Manager" });
        roles.RoleExistsAsync("Manager").Returns(true);
        roles.RoleExistsAsync("Support").Returns(true);
        users.RemoveFromRolesAsync(user, Arg.Any<IEnumerable<string>>()).Returns(IdentityResult.Success);
        users.AddToRolesAsync(user, Arg.Any<IEnumerable<string>>()).Returns(IdentityResult.Success);

        (await service.SetRolesAsync(user.Id, [" "], ct: Ct)).IsFailure.Should().BeTrue();
        (await service.ChangeRoleAsync(user.Id, "Unknown")).IsFailure.Should().BeTrue();
        (await service.SetRolesAsync(user.Id, ["Manager", "Manager"], ct: Ct)).IsSuccess.Should().BeTrue();
        audit.ReceivedCalls().Should().BeEmpty();
        (await service.ChangeRoleAsync(user.Id, "Support")).IsSuccess.Should().BeTrue();
        await audit.Received(1).RecordAsync(actor, "USER_ROLES_CHANGED", "User", user.Id.ToString(), Arg.Any<object>(), Arg.Any<CancellationToken>());

        (await service.AssignCinemasAsync(user.Id, [venue.Id.Value, venue.Id.Value], ct: Ct)).IsSuccess.Should().BeTrue();
        (await service.AssignCinemasAsync(user.Id, [Guid.NewGuid()], ct: Ct)).IsFailure.Should().BeTrue();
        db.ChangeTracker.Clear();
        (await db.UserCinemaAssignments.SingleAsync(Ct)).CinemaId.Should().Be(venue.Id);
        await audit.Received(1).RecordAsync(actor, "USER_CINEMA_ASSIGNMENTS_CHANGED", "User", user.Id.ToString(), Arg.Any<object>(), Ct);
        (await service.AssignCinemasAsync(user.Id, [], ct: Ct)).IsSuccess.Should().BeTrue();
        (await db.UserCinemaAssignments.CountAsync(Ct)).Should().Be(0);
    }

    private static ApplicationDbContext NewContext() => new S6Context(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class S6Context(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}

public class S6ConcurrentTicketScanPostgresTests(PostgresSchemaTemplate template) : IClassFixture<PostgresSchemaTemplate>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_controllers_concurrently_scanning_same_ticket_confirm_exactly_one_entry()
    {
        var (connection, admin, name) = await template.CreateDatabaseAsync();
        try
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(connection, pg => { pg.UseVector(); pg.EnableRetryOnFailure(3); })
                .UseSnakeCaseNamingConvention().Options;

            Guid ticketId;
            Guid ctrl1Id = Guid.NewGuid();
            Guid ctrl2Id = Guid.NewGuid();
            var todayStart = DateTime.UtcNow.Date.AddHours(18);
            if (todayStart <= DateTime.UtcNow) todayStart = DateTime.UtcNow.AddMinutes(30);

            await using (var seed = new ApplicationDbContext(options))
            {
                var cinema = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22");
                var std = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
                var hall = Hall.Create(EntityId<Hall>.New(), "Grand", cinema.Id);
                var seat = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Active, hall.Id, std.Id);
                hall.ApplyLayout([seat]);
                var movie = Movie.CreateManual("Фільм", "Опис", 100, 2026, MovieStatus.Active);
                var pricing = Pricing.New(EntityId<Pricing>.New(), "Standard");
                var session = Session.Create(EntityId<Session>.New(), todayStart, todayStart.AddHours(2), movie.Id, hall.Id, pricing.Id);
                var userId = Guid.NewGuid();
                var user = new User { Id = userId, UserName = "cust@demo.example", Email = "cust@demo.example", FirstName = "C", LastName = "U" };
                var order = Order.New(EntityId<Order>.New(), 200m, userId, session.Id);
                order.MarkAsPaid("tx-scan", "UAH");
                var ticket = Ticket.New(EntityId<Ticket>.New(), 200m, TicketStatus.Valid, order.Id, session.Id, seat.Id);
                ticketId = ticket.Id.Value;

                seed.Cinemas.Add(cinema);
                seed.SeatTypes.Add(std);
                seed.Halls.Add(hall);
                seed.Movies.Add(movie);
                seed.Pricings.Add(pricing);
                seed.Sessions.Add(session);
                seed.Users.Add(user);
                seed.Orders.Add(order);
                seed.Tickets.Add(ticket);
                seed.UserCinemaAssignments.AddRange(
                    UserCinemaAssignment.Create(ctrl1Id, cinema.Id),
                    UserCinemaAssignment.Create(ctrl2Id, cinema.Id));
                await seed.SaveChangesAsync(Ct);
            }

            var c1User = Substitute.For<ICurrentUserService>();
            c1User.UserId.Returns(ctrl1Id);
            c1User.IsInRole(Roles.Controller).Returns(true);
            var c2User = Substitute.For<ICurrentUserService>();
            c2User.UserId.Returns(ctrl2Id);
            c2User.IsInRole(Roles.Controller).Returns(true);

            await using var ctx1 = new ApplicationDbContext(options);
            await using var ctx2 = new ApplicationDbContext(options);

            var t1 = new ValidateTicketCommandHandler(ctx1, TimeProvider.System, c1User, new CinemaAccessService(ctx1))
                .Handle(new ValidateTicketCommand(ticketId), Ct);
            var t2 = new ValidateTicketCommandHandler(ctx2, TimeProvider.System, c2User, new CinemaAccessService(ctx2))
                .Handle(new ValidateTicketCommand(ticketId), Ct);

            var results = await Task.WhenAll(t1, t2);
            results.Count(r => r.IsSuccess).Should().Be(1);
            results.Count(r => r.IsFailure).Should().Be(1);
            results.Single(r => r.IsFailure).Error.Code.Should().BeOneOf("Ticket.Used", "Ticket.Busy");

            await using var verify = new ApplicationDbContext(options);
            (await verify.Tickets.SingleAsync(t => t.Id == new EntityId<Ticket>(ticketId), Ct))
                .TicketStatus.Should().Be(TicketStatus.Used);
        }
        finally
        {
            await using var conn = new Npgsql.NpgsqlConnection(admin);
            await conn.OpenAsync(CancellationToken.None);
            await using var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
