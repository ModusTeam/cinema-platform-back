using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Settings;
using Cinema.Application.Orders.Queries.CalculateCheckoutPreview;
using Cinema.Application.Orders.Services;
using Cinema.Application.Pricings.Commands.CreatePricingVersion;
using Cinema.Application.Pricings.Commands.SetPricingRules;
using Cinema.Application.Pricings.Dtos;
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
using Cinema.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class S4PricingAndGoldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // Weekdays (Mon–Thu): 2026-01-05 is Monday, 2026-01-08 is Thursday
    [InlineData("2026-01-05T06:00:00", 120, 170, 240)] // Mon 06:00 exact lower bound
    [InlineData("2026-01-05T11:59:59", 120, 170, 240)] // Mon 11:59:59
    [InlineData("2026-01-05T12:00:00", 160, 220, 300)] // Mon 12:00 exact boundary -> [12:00, 18:00)
    [InlineData("2026-01-05T18:00:00", 200, 270, 360)] // Mon 18:00 exact boundary -> [18:00, 23:00)
    [InlineData("2026-01-08T23:00:00", 150, 210, 280)] // Thu 23:00 exact boundary -> [23:00, 06:00)
    [InlineData("2026-01-08T23:59:59", 150, 210, 280)] // Thu 23:59:59 still Weekday night
    [InlineData("2026-01-05T00:00:00", 150, 210, 280)] // Mon 00:00 week transition Sun->Mon Weekday night
    [InlineData("2026-01-05T05:59:59", 150, 210, 280)] // Mon 05:59:59 last second of night slot
    // Peak days (Fri–Sun): 2026-01-09 is Friday, 2026-01-10 is Saturday, 2026-01-11 is Sunday
    [InlineData("2026-01-09T00:00:00", 180, 240, 320)] // Fri 00:00 day transition Thu->Fri Peak night
    [InlineData("2026-01-09T06:00:00", 150, 210, 280)] // Fri 06:00 Peak morning
    [InlineData("2026-01-10T12:00:00", 190, 260, 340)] // Sat 12:00 Peak afternoon
    [InlineData("2026-01-10T18:00:00", 230, 310, 400)] // Sat 18:00 Peak evening
    [InlineData("2026-01-10T19:00:00", 230, 310, 400)] // Sat 19:00 Peak evening
    [InlineData("2026-01-11T23:00:00", 180, 240, 320)] // Sun 23:00 Peak night
    [InlineData("2026-01-11T23:59:59", 180, 240, 320)] // Sun 23:59:59 last second of Peak
    public void S4_tariff_table_evaluates_all_slots_half_open_boundaries_and_day_week_transitions(
        string localKyivIso, decimal expectedStd, decimal expectedPrem, decimal expectedVip)
    {
        var stdId = EntityId<SeatType>.New();
        var premId = EntityId<SeatType>.New();
        var vipId = EntityId<SeatType>.New();
        var pricing = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "S4 Baseline");
        foreach (var item in S4ReferenceCatalog.BuildBaselinePricingItems(pricing.Id, stdId, premId, vipId))
            pricing.PricingItems!.Add(item);

        var kyivTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv");
        var localDt = DateTime.SpecifyKind(DateTime.Parse(localKyivIso), DateTimeKind.Unspecified);
        var utcStart = TimeZoneInfo.ConvertTimeToUtc(localDt, kyivTz);

        var calc = new PriceCalculator();
        calc.CalculateTicketPrice(pricing, stdId, utcStart, "2D", "STANDARD", "Europe/Kyiv").TotalPrice.Should().Be(expectedStd);
        calc.CalculateTicketPrice(pricing, premId, utcStart, "2D", "STANDARD", "Europe/Kyiv").TotalPrice.Should().Be(expectedPrem);
        calc.CalculateTicketPrice(pricing, vipId, utcStart, "2D", "STANDARD", "Europe/Kyiv").TotalPrice.Should().Be(expectedVip);
    }

    [Fact]
    public void S4_applies_timezone_dst_and_format_event_surcharges_without_equipment_surcharges()
    {
        var stdId = EntityId<SeatType>.New();
        var premId = EntityId<SeatType>.New();
        var vipId = EntityId<SeatType>.New();
        var pricing = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "S4 Baseline");
        foreach (var item in S4ReferenceCatalog.BuildBaselinePricingItems(pricing.Id, stdId, premId, vipId))
            pricing.PricingItems!.Add(item);

        var calc = new PriceCalculator();
        // Summer DST in Kyiv (UTC+3): Saturday 2026-07-11 19:00 Europe/Kyiv == 16:00 UTC!
        // If UTC were used mistakenly, 16:00 would hit [12:00, 18:00) = 190/260/340 instead of 230/310/400!
        var summerSat19KyivUtc = new DateTime(2026, 7, 11, 16, 0, 0, DateTimeKind.Utc);

        var stdBreakdown = calc.CalculateTicketPrice(pricing, stdId, summerSat19KyivUtc, "3D", "PREMIERE", "Europe/Kyiv");
        stdBreakdown.BasePrice.Should().Be(230m);
        stdBreakdown.FormatSurcharge.Should().Be(40m);
        stdBreakdown.EventSurcharge.Should().Be(50m);
        stdBreakdown.TotalPrice.Should().Be(320m);

        var special2d = calc.CalculateTicketPrice(pricing, vipId, summerSat19KyivUtc, "2D", "SPECIAL", "Europe/Kyiv");
        special2d.BasePrice.Should().Be(400m);
        special2d.FormatSurcharge.Should().Be(0m);
        special2d.EventSurcharge.Should().Be(70m);
        special2d.TotalPrice.Should().Be(470m);

        // Equipment name like "Dolby Atmos" or "Laser" does NOT add any surcharge
        var noEquipSurcharge = calc.CalculateTicketPrice(pricing, stdId, summerSat19KyivUtc, "Dolby Atmos", "STANDARD", "Europe/Kyiv");
        noEquipSurcharge.FormatSurcharge.Should().Be(0m);
        noEquipSurcharge.TotalPrice.Should().Be(230m);
    }

    [Fact]
    public async Task Conflicting_tariff_rules_are_rejected_in_calculator_and_command_handler()
    {
        await using var context = NewContext();
        var std = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        var pricing = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "Conflict Test");
        context.SeatTypes.Add(std);
        context.Pricings.Add(pricing);
        await context.SaveChangesAsync(Ct);

        var anchor = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var setHandler = new SetPricingRulesCommandHandler(context);

        // Overlapping rules [10:00, 14:00) and [12:00, 18:00) rejected
        var overlapResult = await setHandler.Handle(new SetPricingRulesCommand(pricing.Id.Value,
        [
            new(DayOfWeek.Monday, std.Id.Value, 150m, anchor.AddHours(10), anchor.AddHours(14)),
            new(DayOfWeek.Monday, std.Id.Value, 180m, anchor.AddHours(12), anchor.AddHours(18))
        ]), Ct);
        overlapResult.IsFailure.Should().BeTrue();
        overlapResult.Error.Code.Should().Be("Pricing.Conflict");

        // Adjacent half-open rules [06:00, 12:00) and [12:00, 18:00) succeed
        var adjacentResult = await setHandler.Handle(new SetPricingRulesCommand(pricing.Id.Value,
        [
            new(DayOfWeek.Monday, std.Id.Value, 120m, anchor.AddHours(6), anchor.AddHours(12)),
            new(DayOfWeek.Monday, std.Id.Value, 160m, anchor.AddHours(12), anchor.AddHours(18))
        ]), Ct);
        adjacentResult.IsSuccess.Should().BeTrue();

        // Direct PriceCalculator check also throws PricingConflictException if two matching rules exist
        var broken = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "Broken");
        broken.PricingItems!.Add(PricingItem.New(EntityId<PricingItem>.New(), 120m, broken.Id, std.Id, DayOfWeek.Monday, anchor.AddHours(10), anchor.AddHours(14)));
        broken.PricingItems!.Add(PricingItem.New(EntityId<PricingItem>.New(), 150m, broken.Id, std.Id, DayOfWeek.Monday, anchor.AddHours(12), anchor.AddHours(16)));
        Action calcConflict = () => new PriceCalculator().CalculateTicketPrice(
            broken, std.Id, new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc), "2D", "STANDARD", "Europe/Kyiv");
        calcConflict.Should().Throw<PricingConflictException>();
    }

    [Fact]
    public async Task Gold_B_rejects_missing_standard_price_and_deterministically_tie_breaks_equal_VIP_seats()
    {
        await using var context = NewContext();
        var premium = SeatType.New(EntityId<SeatType>.New(), "Premium", null);
        var vip = SeatType.New(EntityId<SeatType>.New(), "VIP", null);
        var cinema = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22", "Europe/Kyiv");
        var hall = Hall.Create(EntityId<Hall>.New(), "Grand", cinema.Id);
        var pricingNoStd = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "No Standard");
        pricingNoStd.PricingItems!.Add(PricingItem.New(EntityId<PricingItem>.New(), 260m, pricingNoStd.Id, premium.Id, null, null, null));
        pricingNoStd.PricingItems!.Add(PricingItem.New(EntityId<PricingItem>.New(), 400m, pricingNoStd.Id, vip.Id, null, null, null));

        var session = Session.Create(EntityId<Session>.New(), DateTime.UtcNow.AddDays(3), DateTime.UtcNow.AddDays(3).AddHours(2),
            EntityId<Movie>.New(), hall.Id, pricingNoStd.Id);

        context.Cinemas.Add(cinema);
        context.Halls.Add(hall);
        context.SeatTypes.AddRange(premium, vip);
        context.Pricings.Add(pricingNoStd);
        context.Sessions.Add(session);
        await context.SaveChangesAsync(Ct);

        var loadedSession = await context.Sessions
            .Include(s => s.Pricing).ThenInclude(p => p!.PricingItems)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall).ThenInclude(h => h!.Cinema)
            .SingleAsync(s => s.Id == session.Id, Ct);

        var goldService = new GoldUpgradePricingService(context, new PriceCalculator());

        // S4 #22: missing Standard price MUST fail with Order.StandardPriceNotFound — NO fallback to Premium!
        var missingStd = await goldService.CalculateAsync(loadedSession,
            [new GoldUpgradeTicketPrice(Guid.NewGuid(), 400m)], Ct);
        missingStd.IsFailure.Should().BeTrue();
        missingStd.Error.Code.Should().Be("Order.StandardPriceNotFound");

        // Now add Standard price and test deterministic tie-break on two equal VIP seats (S4 #18-19)
        var std = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        context.SeatTypes.Add(std);
        context.PricingItems.Add(PricingItem.New(EntityId<PricingItem>.New(), 230m, pricingNoStd.Id, std.Id, null, null, null));
        await context.SaveChangesAsync(Ct);

        loadedSession = await context.Sessions
            .Include(s => s.Pricing).ThenInclude(p => p!.PricingItems)
            .Include(s => s.FormatTechnology)
            .Include(s => s.Hall).ThenInclude(h => h!.Cinema)
            .SingleAsync(s => s.Id == session.Id, Ct);

        var seatSmaller = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var seatLarger = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        // Pass larger GUID first to ensure sorting picks smaller SeatId deterministically
        var tieBreak = await goldService.CalculateAsync(loadedSession,
        [
            new GoldUpgradeTicketPrice(seatLarger, 400m),
            new GoldUpgradeTicketPrice(seatSmaller, 400m)
        ], Ct);
        tieBreak.IsSuccess.Should().BeTrue();
        tieBreak.Value.IsApplied.Should().BeTrue();
        tieBreak.Value.SeatId.Should().Be(seatSmaller);
        tieBreak.Value.DiscountAmount.Should().Be(170m);
    }

    [Fact]
    public async Task S4_control_scenario_and_version_change_after_reservation_preserve_1700_minus_170_minus_600_equals_930()
    {
        await using var context = NewContext();
        var cinema = CinemaVenue.Create(EntityId<CinemaVenue>.New(), "Київ-Центр", "Київ", "вул. Хрещатик, 22", "Europe/Kyiv");
        var t3d = Technology.New(EntityId<Technology>.New(), "3D", TechnologyTypes.VideoFormat);
        var std = SeatType.New(EntityId<SeatType>.New(), "Standard", null);
        var prem = SeatType.New(EntityId<SeatType>.New(), "Premium", null);
        var vip = SeatType.New(EntityId<SeatType>.New(), "VIP", null);
        var hall = Hall.Create(EntityId<Hall>.New(), "Grand", cinema.Id);
        hall.UpdateTechnologies([t3d.Id]);

        var seatStd = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Active, hall.Id, std.Id);
        var seatPrem = Seat.New(EntityId<Seat>.New(), "7", 1, 1, 7, SeatStatus.Active, hall.Id, prem.Id);
        var seatVip1 = Seat.New(new EntityId<Seat>(Guid.Parse("11111111-1111-1111-1111-111111111111")), "9", 1, 1, 9, SeatStatus.Active, hall.Id, vip.Id);
        var seatVip2 = Seat.New(new EntityId<Seat>(Guid.Parse("22222222-2222-2222-2222-222222222222")), "9", 2, 2, 9, SeatStatus.Active, hall.Id, vip.Id);
        hall.ApplyLayout([seatStd, seatPrem, seatVip1, seatVip2]);

        var pricing = Pricing.CreateHybridS4(EntityId<Pricing>.New(), "S4 Baseline");
        var items = S4ReferenceCatalog.BuildBaselinePricingItems(pricing.Id, std.Id, prem.Id, vip.Id);

        var movie = Movie.CreateManual("Прем'єра", "Опис", 120, 2026, MovieStatus.Active);

        // Next future Saturday at 19:00 Europe/Kyiv
        var kyivTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv");
        var todayLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, kyivTz).Date.AddDays(1);
        while (todayLocal.DayOfWeek != DayOfWeek.Saturday) todayLocal = todayLocal.AddDays(1);
        var sat19Utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(todayLocal.AddHours(19), DateTimeKind.Unspecified), kyivTz);

        var session = Session.Create(EntityId<Session>.New(), sat19Utc, sat19Utc.AddHours(2), movie.Id, hall.Id, pricing.Id,
            isLoyaltyPaymentAllowed: true, eventType: "PREMIERE", formatTechnologyId: t3d.Id);

        context.Cinemas.Add(cinema);
        context.Technologies.Add(t3d);
        context.SeatTypes.AddRange(std, prem, vip);
        context.Halls.Add(hall);
        context.Pricings.Add(pricing);
        context.PricingItems.AddRange(items);
        context.Movies.Add(movie);
        context.Sessions.Add(session);
        await context.SaveChangesAsync(Ct);

        var userId = Guid.NewGuid();
        var currentUser = Substitute.For<ICurrentUserService>();
        currentUser.UserId.Returns(userId);
        var loyalty = Substitute.For<ILoyaltyService>();
        loyalty.GetUserLoyaltyProfileAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new LoyaltyProfileDto(600, 600, 0, 0, "GOLD", null, null, false, true));
        // Balance = 600, 50% of 1530 = 765 => max deductible = 600, due = 930
        loyalty.CalculateDiscountAsync(userId, 1530m, Arg.Any<CancellationToken>())
            .Returns((true, 600, 930m));

        var typeProvider = Substitute.For<ISeatTypeProvider>();
        typeProvider.GetName(std.Id).Returns("Standard");
        typeProvider.GetName(prem.Id).Returns("Premium");
        typeProvider.GetName(vip.Id).Returns("VIP");

        var calc = new PriceCalculator();
        var goldService = new GoldUpgradePricingService(context, calc);
        var targetPolicy = new CheckoutPolicyOptions { MinimumLoyaltyPointsToRedeem = S4ReferenceCatalog.TargetModeMinPoints };
        var previewHandler = new CalculateCheckoutPreviewQueryHandler(
            context, currentUser, loyalty, calc, goldService, typeProvider,
            NullLogger<CalculateCheckoutPreviewQueryHandler>.Instance, targetPolicy);

        // S4 Control Scenario: 320 + 400 + 490 + 490 = 1700; GOLD -170 -> 1530; Points -600 -> 930 UAH!
        var previewRes = await previewHandler.Handle(new CalculateCheckoutPreviewQuery(
            session.Id.Value,
            [seatStd.Id.Value, seatPrem.Id.Value, seatVip2.Id.Value, seatVip1.Id.Value],
            UseLoyaltyPoints: true,
            ApplyGoldUpgrade: true,
            RequestedLoyaltyPoints: 600), Ct);

        previewRes.IsSuccess.Should().BeTrue();
        var p = previewRes.Value;
        p.CanCheckout.Should().BeTrue();
        p.OriginalAmount.Should().Be(1700m);
        p.GoldUpgrade.Applied.Should().BeTrue();
        p.GoldUpgrade.SeatId.Should().Be(seatVip1.Id.Value); // deterministic smaller SeatId
        p.GoldUpgrade.DiscountAmount.Should().Be(170m);
        p.GoldUpgrade.PriceBefore.Should().Be(490m);
        p.GoldUpgrade.PriceAfter.Should().Be(320m); // 230 Standard base + 40 3D + 50 Premiere preserved!
        p.AmountAfterGoldUpgrade.Should().Be(1530m);
        p.LoyaltyPoints.Applied.Should().BeTrue();
        p.LoyaltyPoints.PointsToDeduct.Should().Be(600);
        p.FinalAmountToPay.Should().Be(930m);

        // Verify custom points boundaries: 0 allowed, 24 rejected (<25 in target mode), 601 rejected (>600 max)
        var zeroPts = await previewHandler.Handle(new CalculateCheckoutPreviewQuery(
            session.Id.Value, [seatStd.Id.Value, seatPrem.Id.Value, seatVip2.Id.Value, seatVip1.Id.Value],
            UseLoyaltyPoints: true, ApplyGoldUpgrade: true, RequestedLoyaltyPoints: 0), Ct);
        zeroPts.Value.CanCheckout.Should().BeTrue();
        zeroPts.Value.LoyaltyPoints.PointsToDeduct.Should().Be(0);
        zeroPts.Value.FinalAmountToPay.Should().Be(1530m);

        var belowMin = await previewHandler.Handle(new CalculateCheckoutPreviewQuery(
            session.Id.Value, [seatStd.Id.Value, seatPrem.Id.Value, seatVip2.Id.Value, seatVip1.Id.Value],
            UseLoyaltyPoints: true, ApplyGoldUpgrade: true, RequestedLoyaltyPoints: 24), Ct);
        belowMin.Value.CanCheckout.Should().BeFalse();

        var aboveMax = await previewHandler.Handle(new CalculateCheckoutPreviewQuery(
            session.Id.Value, [seatStd.Id.Value, seatPrem.Id.Value, seatVip2.Id.Value, seatVip1.Id.Value],
            UseLoyaltyPoints: true, ApplyGoldUpgrade: true, RequestedLoyaltyPoints: 601), Ct);
        aboveMax.Value.CanCheckout.Should().BeFalse();

        // Reserve tickets with frozen S4 breakdown snapshots, then create Pricing Version 2 with much higher prices
        var seatList = new List<Seat> { seatStd, seatPrem, seatVip1, seatVip2 };
        var stdTotal = calc.CalculateTicketPrice(pricing, std.Id, sat19Utc, "3D", "PREMIERE", "Europe/Kyiv").TotalPrice;
        var priceMap = seatList.ToDictionary(
            s => s.Id,
            s => calc.CalculateTicketPrice(pricing, s.SeatTypeId, sat19Utc, "3D", "PREMIERE", "Europe/Kyiv"));
        var order = Order.CreateWithoutTickets(userId, session, seatList, priceMap.ToDictionary(kv => kv.Key, kv => kv.Value.TotalPrice));
        var tickets = seatList.Select(s =>
        {
            var b = priceMap[s.Id];
            var t = Ticket.Reserve(EntityId<Ticket>.New(), b.TotalPrice, order.Id, session.Id, s.Id, typeProvider.GetName(s.SeatTypeId));
            t.SetPricingBreakdown(b.BasePrice, b.FormatSurcharge, b.EventSurcharge, stdTotal, b.PricingVersion);
            return t;
        }).ToList();
        context.Orders.Add(order);
        context.Tickets.AddRange(tickets);
        await context.SaveChangesAsync(Ct);

        // Create Pricing Version 2 with bumped surcharges — old version remains immutable and reserved order keeps frozen 1700 / 1530 / 930!
        var v2Res = await new CreatePricingVersionCommandHandler(context).Handle(
            new CreatePricingVersionCommand(pricing.Id.Value, Format3DSurcharge: 99m, PremiereSurcharge: 120m), Ct);
        v2Res.IsSuccess.Should().BeTrue();
        var v2 = await context.Pricings.SingleAsync(pr => pr.Id == new EntityId<Pricing>(v2Res.Value), Ct);
        v2.Version.Should().Be(2);
        v2.ParentPricingId.Should().Be(pricing.Id);

        // Preview for the existing reserved OrderId MUST still compute exact 1700 -> 1530 -> 930 from frozen ticket snapshots!
        var postVersionPreview = await previewHandler.Handle(new CalculateCheckoutPreviewQuery(
            session.Id.Value, [], UseLoyaltyPoints: true, ApplyGoldUpgrade: true, OrderId: order.Id.Value, RequestedLoyaltyPoints: 600), Ct);
        postVersionPreview.IsSuccess.Should().BeTrue();
        postVersionPreview.Value.OriginalAmount.Should().Be(1700m);
        postVersionPreview.Value.GoldUpgrade.DiscountAmount.Should().Be(170m);
        postVersionPreview.Value.FinalAmountToPay.Should().Be(930m);
    }

    private static ApplicationDbContext NewContext() => new S4Context(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class S4Context(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
