using System.Text.Json.Serialization;

namespace Cinema.Application.Common.Contracts;

public sealed record RefundConfirmedV1(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("eventId")] Guid EventId,
    [property: JsonPropertyName("refundOperationId")] Guid RefundOperationId,
    [property: JsonPropertyName("orderId")] Guid OrderId,
    [property: JsonPropertyName("purchaseId")] Guid PurchaseId,
    [property: JsonPropertyName("userId")] Guid UserId,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("paidAmount")] decimal PaidAmount,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("confirmedAtUtc")] DateTime ConfirmedAtUtc);

public sealed record NestJsRefundConfirmedEvent(
    [property: JsonPropertyName("pattern")] string Pattern,
    [property: JsonPropertyName("data")] RefundConfirmedV1 Data);
