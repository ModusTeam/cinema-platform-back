using System.Net;
using System.Net.Mail;
using System.Net.Http.Json;
using System.Text.Json;
using Cinema.Application.Common.Contracts;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Notifications;
using Cinema.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Cinema.Infrastructure.Services;

public sealed class SmtpNotificationEmailSender(IOptions<SmtpSettings> options, string environmentName) : INotificationEmailSender
{
    private readonly SmtpSettings _settings = options.Value;
    private static readonly HttpClient Mailpit = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    });

    public async Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(to))
            throw new InvalidOperationException("Recipient email address is empty.");
        if (string.IsNullOrWhiteSpace(_settings.Host) || string.IsNullOrWhiteSpace(_settings.SenderEmail))
            throw new InvalidOperationException("SMTP host or sender email is not configured.");

        if (!_settings.RequiresTls(environmentName))
        {
            // The test sink accepts structured messages directly, without SMTP credentials.
            var endpoint = new UriBuilder(Uri.UriSchemeHttp, _settings.Host, _settings.MailpitApiPort, "api/v1/send");
            using var response = await Mailpit.PostAsJsonAsync(endpoint.Uri, new
            {
                From = new { Email = _settings.SenderEmail, Name = "Cinema Platform" },
                To = new[] { new { Email = to } },
                Subject = subject,
                Text = body
            }, ct);
            response.EnsureSuccessStatusCode();
            return;
        }

        using var client = new SmtpClient(_settings.Host, _settings.Port)
        {
            EnableSsl = true
        };
        if (!string.IsNullOrWhiteSpace(_settings.Username))
        {
            client.Credentials = new NetworkCredential(_settings.Username, _settings.Password);
        }

        using var mailMessage = new MailMessage
        {
            From = new MailAddress(_settings.SenderEmail, "Cinema Platform"),
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        mailMessage.To.Add(to);

        await client.SendMailAsync(mailMessage, ct);
    }
}

public sealed class NotificationDeliveryService(
    IApplicationDbContext context,
    INotificationEmailSender emailSender,
    ILoyaltyService loyaltyService,
    ILogger<NotificationDeliveryService> logger,
    TimeProvider? timeProvider = null,
    IOptions<SmtpSettings>? smtp = null) : INotificationDeliveryService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<Guid> EnqueueAsync(
        Guid notificationId,
        string channel,
        string type,
        Guid userId,
        string payloadJson,
        CancellationToken ct = default)
    {
        var normalizedChannel = channel.Trim().ToLowerInvariant();
        var existing = await context.NotificationDeliveries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.NotificationId == notificationId && x.Channel == normalizedChannel, ct);
        if (existing is not null) return existing.Id;

        var delivery = NotificationDelivery.Create(notificationId, normalizedChannel, type, userId, payloadJson, UtcNow());
        context.NotificationDeliveries.Add(delivery);
        try
        {
            await context.SaveChangesAsync(ct);
            return delivery.Id;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            context.ClearChangeTracker();
            var raced = await context.NotificationDeliveries.AsNoTracking()
                .SingleAsync(x => x.NotificationId == notificationId && x.Channel == normalizedChannel, ct);
            return raced.Id;
        }
    }

    public async Task<int> ProcessDueDeliveriesAsync(CancellationToken ct = default)
    {
        var now = UtcNow();
        var dueIds = await context.NotificationDeliveries.AsNoTracking()
            .Where(x => (x.Status == NotificationDeliveryStatus.Pending && x.NextAttemptAtUtc <= now)
                     || (x.Status == NotificationDeliveryStatus.Processing && x.LeaseExpiresAtUtc <= now))
            .OrderBy(x => x.NextAttemptAtUtc)
            .ThenBy(x => x.Id)
            .Take(50)
            .Select(x => x.Id)
            .ToListAsync(ct);

        int processed = 0;
        foreach (var id in dueIds)
        {
            ct.ThrowIfCancellationRequested();
            if (await ProcessSingleAsync(id, ct)) processed++;
        }
        return processed;
    }

    public async Task<bool> ManualReplayAsync(Guid deliveryId, CancellationToken ct = default)
    {
        var delivery = await context.NotificationDeliveries.SingleOrDefaultAsync(x => x.Id == deliveryId, ct);
        if (delivery is null || !delivery.RequeueFromQuarantine(UtcNow())) return false;
        if (!await SaveOwnedAsync(delivery, ct)) return false;
        return await ProcessSingleAsync(deliveryId, ct);
    }

    private async Task<bool> SaveOwnedAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        try
        {
            await context.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count == 1 && ex.Entries[0].Entity == delivery)
        {
            await ex.Entries[0].ReloadAsync(ct);
            return false;
        }
    }

    private async Task<bool> ProcessSingleAsync(Guid deliveryId, CancellationToken ct)
    {
        var delivery = await context.NotificationDeliveries.SingleOrDefaultAsync(x => x.Id == deliveryId, ct);
        if (delivery is null) return false;

        var leaseToken = Guid.NewGuid();
        var claimTime = UtcNow();
        if (!delivery.TryClaim(leaseToken, claimTime, LeaseDuration)) return false;
        int ownerVersion = delivery.OwnerVersion;
        if (!await SaveOwnedAsync(delivery, ct)) return false;

        try
        {
            if (delivery.Type == "loyalty.points_expiring" && delivery.Channel == "email")
            {
                return await ExecutePointsExpiringEmailAsync(delivery, leaseToken, ownerVersion, ct);
            }

            delivery.RecordFailure(leaseToken, ownerVersion, $"Unsupported notification type/channel: {delivery.Type}/{delivery.Channel}", UtcNow());
            await SaveOwnedAsync(delivery, CancellationToken.None);
            return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Notification delivery {DeliveryId} (attempt {Attempt}/{Max}) failed.",
                delivery.Id, delivery.Attempts, delivery.MaxAttempts);
            delivery.RecordFailure(leaseToken, ownerVersion, ex.Message, UtcNow());
            await SaveOwnedAsync(delivery, CancellationToken.None);
            return false;
        }
    }

    private async Task<bool> ExecutePointsExpiringEmailAsync(
        NotificationDelivery delivery,
        Guid leaseToken,
        int ownerVersion,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<PointsExpiringPayload>(delivery.PayloadJson)
            ?? throw new InvalidOperationException("Invalid PointsExpiringPayload JSON.");

        var now = UtcNow();
        if (payload.ExpiresAt <= now)
        {
            delivery.MarkSkippedStale(leaseToken, ownerVersion, "Points expiry deadline already passed.", now);
            return await SaveOwnedAsync(delivery, ct);
        }

        // D7 relevance check: verify current available balance before sending reminder.
        var profile = await loyaltyService.GetUserLoyaltyProfileAsync(delivery.UserId, ct);
        if (!string.IsNullOrEmpty(payload.ExpirySourceKey) && payload.ExpirySourceKey != profile.ExpirySourceKey)
        {
            delivery.MarkSkippedStale(leaseToken, ownerVersion, "Expiring points source group changed.", UtcNow());
            return await SaveOwnedAsync(delivery, ct);
        }
        int currentPoints = profile.ExpiringPoints > 0
            ? Math.Min(profile.Balance, profile.ExpiringPoints)
            : profile.Balance;
        if (currentPoints <= 0 || !DateTimeOffset.TryParse(profile.BalanceExpiresAt,
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var expiry)
            || expiry.UtcDateTime != payload.ExpiresAt || payload.ExpiresAt <= UtcNow())
        {
            delivery.MarkSkippedStale(leaseToken, ownerVersion, "Balance is empty or its expiry changed.", UtcNow());
            return await SaveOwnedAsync(delivery, ct);
        }

        var user = await context.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == delivery.UserId, ct);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            delivery.MarkSkippedStale(leaseToken, ownerVersion, "User not found or has no email address.", UtcNow());
            return await SaveOwnedAsync(delivery, ct);
        }

        int pointsToDisplay = profile.ExpiringPoints > 0 ? currentPoints : Math.Min(payload.Points, currentPoints);
        var subject = "Ваші бали лояльності скоро згорять!";
        var body = $"""
            Привіт, {user.FirstName}!

            Баланс: {profile.Balance} балів.
            Нагадуємо, що ваші {pointsToDisplay} бонусних балів згорять {payload.ExpiresAt:dd.MM.yyyy}.
            Встигніть використати їх на найближчий сеанс!

            Ваш кінотеатр.
            """;

        if (smtp?.Value.SessionsUrl is { IsAbsoluteUri: true } sessions &&
            (sessions.Scheme == Uri.UriSchemeHttps || (sessions.IsLoopback && sessions.Scheme == Uri.UriSchemeHttp)))
            body += $"\n\nВибрати сеанс: {sessions.AbsoluteUri}";

        var beforeSend = UtcNow();
        if (payload.ExpiresAt <= beforeSend || !await context.NotificationDeliveries.AsNoTracking()
                .AnyAsync(x => x.Id == delivery.Id && x.LeaseToken == leaseToken &&
                    x.OwnerVersion == ownerVersion && x.LeaseExpiresAtUtc > beforeSend, ct))
            return false;

        await emailSender.SendAsync(user.Email, subject, body, ct);
        return delivery.MarkDelivered(leaseToken, ownerVersion, UtcNow())
            && await SaveOwnedAsync(delivery, CancellationToken.None);
    }
}
