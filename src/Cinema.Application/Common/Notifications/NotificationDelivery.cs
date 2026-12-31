namespace Cinema.Application.Common.Notifications;

public enum NotificationDeliveryStatus
{
    Pending = 0,
    Processing = 1,
    Delivered = 2,
    Quarantined = 3,
    SkippedStale = 4
}

public sealed class NotificationDelivery
{
    public Guid Id { get; private set; }
    public Guid NotificationId { get; private set; }
    public string Channel { get; private set; } = string.Empty;
    public string Type { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public string PayloadJson { get; private set; } = string.Empty;
    public NotificationDeliveryStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public int MaxAttempts { get; private set; } = 5;
    public int OwnerVersion { get; private set; }
    public Guid? LeaseToken { get; private set; }
    public DateTime? LeaseExpiresAtUtc { get; private set; }
    public DateTime NextAttemptAtUtc { get; private set; }
    public DateTime? DeliveredAtUtc { get; private set; }
    public DateTime? QuarantinedAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private NotificationDelivery() { }

    public static NotificationDelivery Create(
        Guid notificationId,
        string channel,
        string type,
        Guid userId,
        string payloadJson,
        DateTime nowUtc,
        int maxAttempts = 5)
    {
        if (notificationId == Guid.Empty) throw new ArgumentException("NotificationId is required.", nameof(notificationId));
        if (string.IsNullOrWhiteSpace(channel)) throw new ArgumentException("Channel is required.", nameof(channel));
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("Type is required.", nameof(type));

        return new NotificationDelivery
        {
            Id = Guid.NewGuid(),
            NotificationId = notificationId,
            Channel = channel.Trim().ToLowerInvariant(),
            Type = type.Trim(),
            UserId = userId,
            PayloadJson = payloadJson,
            Status = NotificationDeliveryStatus.Pending,
            Attempts = 0,
            MaxAttempts = Math.Max(1, maxAttempts),
            OwnerVersion = 0,
            NextAttemptAtUtc = nowUtc,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };
    }

    public bool TryClaim(Guid leaseToken, DateTime nowUtc, TimeSpan leaseDuration)
    {
        bool claimable = Status == NotificationDeliveryStatus.Pending && NextAttemptAtUtc <= nowUtc
            || Status == NotificationDeliveryStatus.Processing && LeaseExpiresAtUtc <= nowUtc;
        if (!claimable) return false;

        Status = NotificationDeliveryStatus.Processing;
        Attempts += 1;
        OwnerVersion += 1;
        LeaseToken = leaseToken;
        LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        UpdatedAtUtc = nowUtc;
        return true;
    }

    public bool Owns(Guid leaseToken, int ownerVersion)
        => Status == NotificationDeliveryStatus.Processing
           && LeaseToken == leaseToken
           && OwnerVersion == ownerVersion;

    public bool MarkDelivered(Guid leaseToken, int ownerVersion, DateTime nowUtc)
    {
        if (!Owns(leaseToken, ownerVersion) || LeaseExpiresAtUtc <= nowUtc) return false;
        Status = NotificationDeliveryStatus.Delivered;
        DeliveredAtUtc = nowUtc;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        LastError = null;
        UpdatedAtUtc = nowUtc;
        return true;
    }

    public bool MarkSkippedStale(Guid leaseToken, int ownerVersion, string reason, DateTime nowUtc)
    {
        if (!Owns(leaseToken, ownerVersion) || LeaseExpiresAtUtc <= nowUtc) return false;
        Status = NotificationDeliveryStatus.SkippedStale;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        LastError = Truncate(reason);
        UpdatedAtUtc = nowUtc;
        return true;
    }

    public bool RecordFailure(Guid leaseToken, int ownerVersion, string error, DateTime nowUtc)
    {
        if (!Owns(leaseToken, ownerVersion) || LeaseExpiresAtUtc <= nowUtc) return false;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        LastError = Truncate(error);
        UpdatedAtUtc = nowUtc;

        if (Attempts >= MaxAttempts)
        {
            Status = NotificationDeliveryStatus.Quarantined;
            QuarantinedAtUtc = nowUtc;
        }
        else
        {
            Status = NotificationDeliveryStatus.Pending;
            var backoffSeconds = Math.Min(300, 5 * (int)Math.Pow(2, Math.Min(Attempts - 1, 6)));
            NextAttemptAtUtc = nowUtc.AddSeconds(backoffSeconds);
        }
        return true;
    }

    public bool RequeueFromQuarantine(DateTime nowUtc)
    {
        if (Status != NotificationDeliveryStatus.Quarantined) return false;
        OwnerVersion++;
        Status = NotificationDeliveryStatus.Pending;
        Attempts = 0;
        QuarantinedAtUtc = null;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        NextAttemptAtUtc = nowUtc;
        LastError = null;
        UpdatedAtUtc = nowUtc;
        return true;
    }

    private static string Truncate(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : (value.Length <= 512 ? value : value[..512]);
}

public interface INotificationEmailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken ct = default);
}

public interface INotificationDeliveryService
{
    Task<Guid> EnqueueAsync(Guid notificationId, string channel, string type, Guid userId, string payloadJson, CancellationToken ct = default);
    Task<int> ProcessDueDeliveriesAsync(CancellationToken ct = default);
    Task<bool> ManualReplayAsync(Guid deliveryId, CancellationToken ct = default);
}
