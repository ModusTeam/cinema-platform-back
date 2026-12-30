using System.Text.Json;
using Cinema.Application.Common.Contracts;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Notifications;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Messaging.Consumers;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class ExpiryNotificationTests
{
    [Theory]
    [InlineData("Production", "mailpit", 1025, "", true)]
    [InlineData("Testing", "smtp.example", 1025, "", true)]
    [InlineData("Testing", "mailpit", 587, "", true)]
    [InlineData("Testing", "mailpit", 1025, "user", true)]
    [InlineData("Testing", "mailpit", 1025, "", false)]
    [InlineData("Testing", "127.0.0.1", 1025, "", false)]
    public void Only_isolated_Mailpit_without_credentials_can_use_plaintext(
        string environment, string host, int port, string username, bool requireTls)
    {
        var settings = new Cinema.Infrastructure.Options.SmtpSettings
        {
            Host = host, Port = port, Username = username
        };
        settings.RequiresTls(environment).Should().Be(requireTls);
    }

    [Fact]
    public async Task Mailpit_receives_only_the_next_expiring_amount_and_skips_spent_points()
    {
        if (Environment.GetEnvironmentVariable("CINEMA_TEST_MAILPIT") != "loopback")
            Assert.Skip("Run tests/checkout-e2e/mailpit.ps1 with disposable loopback Mailpit.");

        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        const string recipient = "expiring@demo.example";
        context.Users.Add(new User { Id = userId, FirstName = "Тест", UserName = recipient, Email = recipient });
        await context.SaveChangesAsync(ct);
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(now);
        var deadline = now.AddDays(1);
        var loyalty = Substitute.For<ILoyaltyService>();
        var profile = new LoyaltyProfileDto(300, 300, 300, 1, "SILVER", null, deadline.ToString("O"), false, false,
            ExpiringPoints: 40);
        loyalty.GetUserLoyaltyProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => profile);
        var sender = new SmtpNotificationEmailSender(Microsoft.Extensions.Options.Options.Create(
            new Cinema.Infrastructure.Options.SmtpSettings
            {
                Host = "127.0.0.1", Port = 1025, SenderEmail = "cinema@demo.example",
                MailpitApiPort = int.Parse(Environment.GetEnvironmentVariable("CINEMA_MAILPIT_API_PORT") ?? "8025")
            }), "Testing");
        var service = new NotificationDeliveryService(context, sender, loyalty,
            NullLogger<NotificationDeliveryService>.Instance, clock);
        var consumer = new PointsExpiringConsumer(service, NullLogger<PointsExpiringConsumer>.Instance);
        async Task Deliver(Guid id)
        {
            var payload = new PointsExpiringPayload(userId, 40, deadline, id, "30d");
            var message = Substitute.For<ConsumeContext<PointsExpiringMessage>>();
            message.Message.Returns(new PointsExpiringMessage("loyalty.points_expiring", payload));
            await consumer.Consume(message);
            await consumer.Consume(message);
            await service.ProcessDueDeliveriesAsync(ct);
        }
        await Deliver(Guid.NewGuid());
        profile = profile with { Balance = 260, BalanceExpiresAt = now.AddDays(3).ToString("O"), ExpiringPoints = 35 };
        await Deliver(Guid.NewGuid());
        var deliveries = await context.NotificationDeliveries.ToListAsync(ct);
        deliveries.Should().HaveCount(2);
        deliveries.Count(d => d.Status == NotificationDeliveryStatus.Delivered).Should().Be(1);
        deliveries.Single(d => d.Status == NotificationDeliveryStatus.SkippedStale)
            .LastError.Should().Be("Balance is empty or its expiry changed.");
    }

    [Fact]
    public async Task ExpiryDeliveryRetry_Deduplicates_Retries_Quarantines_And_ManualReplays_With_Relevance_Check()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        context.Users.Add(new User
        {
            Id = userId,
            FirstName = "Olena",
            Email = "olena@cinema.test",
            UserName = "olena@cinema.test"
        });
        await context.SaveChangesAsync(ct);

        var clock = new MutableClock(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        var expiresAt = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var notificationId = Guid.NewGuid();
        var emailSender = Substitute.For<INotificationEmailSender>();
        var loyalty = Substitute.For<ILoyaltyService>();
        loyalty.GetUserLoyaltyProfileAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new LoyaltyProfileDto(300, 300, 300, 1, "SILVER", null, expiresAt.ToString("O"), false, false, ExpiringPoints: 40));

        var service = new NotificationDeliveryService(
            context, emailSender, loyalty, NullLogger<NotificationDeliveryService>.Instance, clock);
        var consumer = new PointsExpiringConsumer(service, NullLogger<PointsExpiringConsumer>.Instance);

        var payload = new PointsExpiringPayload(userId, 30, expiresAt, notificationId, "30d");
        var consumeCtx = Substitute.For<ConsumeContext<PointsExpiringMessage>>();
        consumeCtx.Message.Returns(new PointsExpiringMessage("loyalty.points_expiring", payload));
        consumeCtx.CancellationToken.Returns(ct);

        // Duplicate broker delivery creates only ONE durable delivery intent before ACK, with 0 inline SMTP calls.
        await consumer.Consume(consumeCtx);
        await consumer.Consume(consumeCtx);

        (await context.NotificationDeliveries.CountAsync(ct)).Should().Be(1);
        await emailSender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, ct);

        // SMTP outage causes bounded retries with exponential backoff, then Quarantine.
        emailSender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("SMTP connection refused")));

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await service.ProcessDueDeliveriesAsync(ct);
            clock.Advance(TimeSpan.FromMinutes(10));
        }

        var quarantined = await context.NotificationDeliveries.SingleAsync(ct);
        quarantined.Status.Should().Be(NotificationDeliveryStatus.Quarantined);
        quarantined.Attempts.Should().Be(5);
        quarantined.QuarantinedAtUtc.Should().NotBeNull();

        // SMTP recovers -> operator triggers manual replay -> succeeds once and delivers email.
        int sentCount = 0;
        emailSender.SendAsync("olena@cinema.test", Arg.Any<string>(), Arg.Is<string>(b => b.Contains("40 бонусних балів")), Arg.Any<CancellationToken>())
            .Returns(_ => { sentCount++; return Task.CompletedTask; });

        var replayed = await service.ManualReplayAsync(quarantined.Id, ct);
        replayed.Should().BeTrue();
        sentCount.Should().Be(1);

        var delivered = await context.NotificationDeliveries.SingleAsync(ct);
        delivered.Status.Should().Be(NotificationDeliveryStatus.Delivered);
        delivered.DeliveredAtUtc.Should().NotBeNull();
        await emailSender.Received().SendAsync("olena@cinema.test", Arg.Any<string>(),
            Arg.Is<string>(body => body.Contains("40 бонусних балів")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    [InlineData(260)]
    [InlineData(200, true)]
    public async Task ExpiryDelivery_Skips_Zero_Extended_Or_Replaced_Sources(int balance, bool replaced = false)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, FirstName = "Ivan", Email = "ivan@cinema.test", UserName = "ivan@cinema.test" });
        await context.SaveChangesAsync(ct);

        var clock = new MutableClock(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        var emailSender = Substitute.For<INotificationEmailSender>();
        var loyalty = Substitute.For<ILoyaltyService>();
        loyalty.GetUserLoyaltyAsync(userId, Arg.Any<CancellationToken>()).Returns((balance, "BRONZE"));
        loyalty.GetUserLoyaltyProfileAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new LoyaltyProfileDto(balance, 300, 300, 0, "BRONZE", null, replaced ? "2026-12-20T10:00:00Z" : "2027-12-20T10:00:00Z",
                false, false, ExpiringPoints: 200, ExpirySourceKey: "new"));

        var service = new NotificationDeliveryService(
            context, emailSender, loyalty, NullLogger<NotificationDeliveryService>.Instance, clock);

        var payload = new PointsExpiringPayload(userId, 200, new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc), Guid.NewGuid(), "30d", replaced ? "old" : null);
        await service.EnqueueAsync(payload.NotificationId!.Value, "email", "loyalty.points_expiring", userId, JsonSerializer.Serialize(payload), ct);

        await service.ProcessDueDeliveriesAsync(ct);

        var delivery = await context.NotificationDeliveries.SingleAsync(ct);
        delivery.Status.Should().Be(NotificationDeliveryStatus.SkippedStale);
        await emailSender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, ct);
    }

    [Fact]
    public async Task ExpiryDelivery_At_Exact_Deadline_Skips_Before_Contacting_Loyalty_Or_Smtp()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var context = CreateContext();
        var deadline = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(deadline.AddSeconds(-1));
        var sender = Substitute.For<INotificationEmailSender>();
        var loyalty = Substitute.For<ILoyaltyService>();
        var service = new NotificationDeliveryService(
            context, sender, loyalty, NullLogger<NotificationDeliveryService>.Instance, clock);
        var id = Guid.NewGuid();
        var payload = new PointsExpiringPayload(Guid.NewGuid(), 40, deadline, id, "30d");
        await service.EnqueueAsync(id, "email", "loyalty.points_expiring", payload.UserId,
            JsonSerializer.Serialize(payload), ct);

        clock.Advance(TimeSpan.FromSeconds(1));
        await service.ProcessDueDeliveriesAsync(ct);

        var delivery = await context.NotificationDeliveries.SingleAsync(ct);
        delivery.Status.Should().Be(NotificationDeliveryStatus.SkippedStale);
        delivery.LastError.Should().Be("Points expiry deadline already passed.");
        await loyalty.DidNotReceiveWithAnyArgs().GetUserLoyaltyProfileAsync(default, ct);
        await sender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, ct);
    }

    [Fact]
    public void NotificationDelivery_Fences_Stale_Worker_After_Lease_Takeover()
    {
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var delivery = NotificationDelivery.Create(Guid.NewGuid(), "email", "loyalty.points_expiring", Guid.NewGuid(), "{}", now);

        var lease1 = Guid.NewGuid();
        delivery.TryClaim(lease1, now, TimeSpan.FromSeconds(30)).Should().BeTrue();
        var v1 = delivery.OwnerVersion;

        // Lease expires and worker 2 takes over.
        var lease2 = Guid.NewGuid();
        delivery.TryClaim(lease2, now.AddSeconds(31), TimeSpan.FromSeconds(30)).Should().BeTrue();
        var v2 = delivery.OwnerVersion;
        v2.Should().BeGreaterThan(v1);

        // Stale worker 1 cannot mark Delivered or fail the newer owner's attempt.
        delivery.MarkDelivered(lease1, v1, now.AddSeconds(32)).Should().BeFalse();
        delivery.RecordFailure(lease1, v1, "stale error", now.AddSeconds(32)).Should().BeFalse();

        // Active worker 2 succeeds.
        delivery.MarkDelivered(lease2, v2, now.AddSeconds(33)).Should().BeTrue();
        delivery.Status.Should().Be(NotificationDeliveryStatus.Delivered);
    }

    private sealed class MutableClock(DateTime initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        return new NotificationTestDbContext(options);
    }

    private sealed class NotificationTestDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Movie>().Ignore(movie => movie.Embedding);
        }
    }
}
