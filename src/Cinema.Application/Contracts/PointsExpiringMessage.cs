namespace Cinema.Application.Common.Contracts;

public record PointsExpiringPayload(
    Guid UserId,
    int Points,
    DateTime ExpiresAt,
    Guid? NotificationId = null,
    string? Window = null,
    string? ExpirySourceKey = null
);

public record PointsExpiringMessage(
    string Pattern,
    PointsExpiringPayload Data
);