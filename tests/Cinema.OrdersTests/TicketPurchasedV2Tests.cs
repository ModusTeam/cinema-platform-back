using Cinema.Application.Common.Settings;
using Cinema.Application.Orders.EventHandlers;
using Cinema.Application.Orders.IntegrationEvents;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Events;
using Cinema.Infrastructure.Persistence;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class TicketPurchasedV2Tests
{
    [Theory]
    [InlineData(new[] { "Standard", "Standard" }, 2, 0)]
    [InlineData(new[] { "Standard", "VIP" }, 2, 1)]
    [InlineData(new[] { "VIP", "VIP" }, 2, 2)]
    [InlineData(new[] { "Standard", "Premium", "VIP", "Premium" }, 4, 1)]
    public async Task MixedVipPurchase_Emits_TicketPurchased_V2_With_Accurate_Composition(
        string[] seatClasses, int expectedTicketCount, int expectedVipCount)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var (order, _) = await SeedPaidOrderAsync(context, seatClasses, ct);

        NestJsTicketPurchasedEvent? sent = null;
        var endpoint = Substitute.For<ISendEndpoint>();
        endpoint.Send(Arg.Do<NestJsTicketPurchasedEvent>(e => sent = e), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var sendProvider = Substitute.For<ISendEndpointProvider>();
        sendProvider.GetSendEndpoint(new Uri("queue:loyalty_ticket_purchased")).Returns(endpoint);

        var handler = new OrderPaidIntegrationEventHandler(
            Substitute.For<IPublishEndpoint>(),
            sendProvider,
            context,
            Options.Create(new FrontendSettings { BaseUrl = "https://cinema.test", TicketDownloadPath = "tickets/{0}" }),
            NullLogger<OrderPaidIntegrationEventHandler>.Instance);

        await handler.Handle(new OrderPaidEvent(order), ct);

        sent.Should().NotBeNull();
        sent!.Pattern.Should().Be("TicketPurchased");
        sent.Data.SchemaVersion.Should().Be(2);
        sent.Data.TicketCount.Should().Be(expectedTicketCount);
        sent.Data.VipTicketCount.Should().Be(expectedVipCount);
        sent.Data.OrderId.Should().Be(order.Id.Value);
        sent.Data.EventId.Should().Be(order.Id.Value);
        sent.Data.SessionId.Should().Be(order.SessionId.Value);
    }

    [Fact]
    public async Task Missing_Snapshot_Does_Not_Infer_Vip_From_Current_Seat()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var (order, _) = await SeedPaidOrderAsync(context, ["VIP", "Standard"], ct);
        context.Entry(await context.Tickets.FirstAsync(ct)).Property(t => t.SeatClassSnapshot).CurrentValue = null;
        await context.SaveChangesAsync(ct);

        NestJsTicketPurchasedEvent? sent = null;
        var endpoint = Substitute.For<ISendEndpoint>();
        endpoint.Send(Arg.Do<NestJsTicketPurchasedEvent>(e => sent = e), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var sendProvider = Substitute.For<ISendEndpointProvider>();
        sendProvider.GetSendEndpoint(new Uri("queue:loyalty_ticket_purchased")).Returns(endpoint);

        var handler = new OrderPaidIntegrationEventHandler(
            Substitute.For<IPublishEndpoint>(),
            sendProvider,
            context,
            Options.Create(new FrontendSettings { BaseUrl = "https://cinema.test", TicketDownloadPath = "tickets/{0}" }),
            NullLogger<OrderPaidIntegrationEventHandler>.Instance);

        await handler.Handle(new OrderPaidEvent(order), ct);

        sent.Should().NotBeNull();
        sent!.Pattern.Should().Be("TicketPurchased");
        sent!.Data.SchemaVersion.Should().Be(1);
        sent.Data.TicketCount.Should().BeNull();
        sent.Data.VipTicketCount.Should().BeNull();
    }

    [Fact]
    public async Task Ticket_SeatClassSnapshot_Remains_Immutable_If_Hall_SeatType_Changes_After_Reservation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var (order, seats) = await SeedPaidOrderAsync(context, ["VIP", "Standard"], ct);

        // Mutate the seat's type in the hall AFTER the ticket snapshot was taken at reservation.
        var standardType = await context.SeatTypes.FirstAsync(st => st.Name == "Standard", ct);
        var seat = await context.Seats.SingleAsync(s => s.Id == seats[0].Id, ct);
        context.Entry(seat).Property(s => s.SeatTypeId).CurrentValue = standardType.Id;
        await context.SaveChangesAsync(ct);

        NestJsTicketPurchasedEvent? sent = null;
        var endpoint = Substitute.For<ISendEndpoint>();
        endpoint.Send(Arg.Do<NestJsTicketPurchasedEvent>(e => sent = e), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var sendProvider = Substitute.For<ISendEndpointProvider>();
        sendProvider.GetSendEndpoint(new Uri("queue:loyalty_ticket_purchased")).Returns(endpoint);

        var handler = new OrderPaidIntegrationEventHandler(
            Substitute.For<IPublishEndpoint>(),
            sendProvider,
            context,
            Options.Create(new FrontendSettings { BaseUrl = "https://cinema.test", TicketDownloadPath = "tickets/{0}" }),
            NullLogger<OrderPaidIntegrationEventHandler>.Instance);

        await handler.Handle(new OrderPaidEvent(order), ct);

        sent.Should().NotBeNull();
        sent!.Data.SchemaVersion.Should().Be(2);
        sent.Data.TicketCount.Should().Be(2);
        sent.Data.VipTicketCount.Should().Be(1);
    }

    private static async Task<(Order Order, List<Seat> Seats)> SeedPaidOrderAsync(
        ApplicationDbContext context, string[] seatClasses, CancellationToken ct)
    {
        var hall = Hall.Create(EntityId<Hall>.New(), "V2 Hall");
        var typeByName = new Dictionary<string, SeatType>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in seatClasses.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var st = SeatType.New(EntityId<SeatType>.New(), name, null);
            typeByName[name] = st;
            context.SeatTypes.Add(st);
        }

        var seats = new List<Seat>();
        for (int i = 0; i < seatClasses.Length; i++)
        {
            seats.Add(Seat.New(EntityId<Seat>.New(), "A", i + 1, 1, i + 1,
                SeatStatus.Active, hall.Id, typeByName[seatClasses[i]].Id));
        }
        hall.ApplyLayout(seats);

        var start = DateTime.UtcNow.AddHours(2);
        var session = Session.Create(EntityId<Session>.New(), start, start.AddHours(2),
            EntityId<Movie>.New(), hall.Id, EntityId<Pricing>.New(), true);
        var order = Order.New(EntityId<Order>.New(), seatClasses.Length * 100m, Guid.NewGuid(), session.Id);
        order.MarkAsPaid("tx-v2", "UAH");

        for (int i = 0; i < seats.Count; i++)
        {
            var ticket = Ticket.Reserve(EntityId<Ticket>.New(), 100m, order.Id, session.Id, seats[i].Id, seatClasses[i]);
            ticket.ConfirmPurchase(order);
            context.Tickets.Add(ticket);
        }

        context.Halls.Add(hall);
        context.Sessions.Add(session);
        context.Orders.Add(order);
        await context.SaveChangesAsync(ct);
        return (order, seats);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        return new V2TestDbContext(options);
    }

    private sealed class V2TestDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
