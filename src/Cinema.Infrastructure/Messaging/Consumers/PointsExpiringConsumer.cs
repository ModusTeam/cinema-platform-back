using System.Text.Json;
using Cinema.Application.Common.Contracts;
using Cinema.Application.Common.Notifications;
using Cinema.Application.Common.Utils;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Messaging.Consumers;

public class PointsExpiringConsumer(
    INotificationDeliveryService deliveryService,
    ILogger<PointsExpiringConsumer> logger) : IConsumer<PointsExpiringMessage>
{
    public async Task Consume(ConsumeContext<PointsExpiringMessage> contextMsg)
    {
        var message = contextMsg.Message;

        if (message.Pattern != "loyalty.points_expiring")
            return;

        var payload = message.Data;
        var notificationId = payload.NotificationId
            ?? DeterministicGuid.Create(
                $"points-expiring:{payload.UserId:D}:{payload.ExpiresAt.ToUniversalTime():O}:{payload.Window ?? "30d"}");

        // D7: persist deduplicated (notificationId, channel) delivery intent before RabbitMQ ACK.
        // Actual SMTP sending happens asynchronously in NotificationDeliveryWorker so mail outages never block checkout.
        var deliveryId = await deliveryService.EnqueueAsync(
            notificationId,
            channel: "email",
            type: message.Pattern,
            userId: payload.UserId,
            payloadJson: JsonSerializer.Serialize(payload),
            ct: contextMsg.CancellationToken);

        logger.LogInformation(
            "Accepted points expiry notification {NotificationId} as delivery {DeliveryId} for user {UserId}",
            notificationId, deliveryId, payload.UserId);
    }
}
