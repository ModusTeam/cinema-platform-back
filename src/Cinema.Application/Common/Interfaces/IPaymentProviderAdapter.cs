namespace Cinema.Application.Common.Interfaces;

public enum PaymentProviderStatus
{
    Pending = 0,
    RequiresAction = 1,
    Unknown = 2,
    Succeeded = 3,
    Declined = 4,
    Conflict = 5
}

public enum PaymentWebhookOperationType
{
    Payment = 0,
    Refund = 1
}

public sealed record CreatePaymentProviderRequest(
    Guid AttemptId,
    string IdempotencyKey,
    decimal Amount,
    string Currency,
    string PaymentToken,
    string? ReturnUrl = null);

public sealed record GetPaymentStatusRequest(
    Guid AttemptId,
    string IdempotencyKey,
    string? ProviderPaymentId,
    decimal ExpectedAmount,
    string ExpectedCurrency);

public sealed record PaymentProviderResult(
    PaymentProviderStatus Status,
    string? ProviderPaymentId = null,
    decimal? Amount = null,
    string? Currency = null,
    string? ActionUrl = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTime? OccurredAtUtc = null);

public sealed record CreateRefundProviderRequest(
    Guid OperationId,
    string RefundIdempotencyKey,
    string ProviderPaymentId,
    decimal Amount,
    string Currency,
    string? Reason = null);

public sealed record GetRefundStatusRequest(
    Guid OperationId,
    string RefundIdempotencyKey,
    string? ProviderRefundId,
    string ProviderPaymentId,
    decimal ExpectedAmount,
    string ExpectedCurrency);

public sealed record RefundProviderResult(
    PaymentProviderStatus Status,
    string? ProviderRefundId = null,
    decimal? Amount = null,
    string? Currency = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTime? OccurredAtUtc = null);

public sealed record PaymentWebhookPayload(
    string RawBody,
    IReadOnlyDictionary<string, string> Headers);

public sealed record NormalizedPaymentWebhookEvent(
    string EventId,
    PaymentWebhookOperationType OperationType,
    string IdempotencyKey,
    string ProviderReference,
    PaymentProviderStatus Status,
    decimal Amount,
    string Currency,
    DateTime OccurredAtUtc,
    string? ErrorCode = null);

public sealed record WebhookVerificationResult(
    bool IsValid,
    NormalizedPaymentWebhookEvent? Event = null,
    string? RejectionReason = null);

/// <summary>
/// Five-operation provider boundary defined by D2.
/// Provider adapters normalize external responses to internal Payments statuses
/// and never access Orders, Tickets, or CinemaLoyalty tables directly.
/// </summary>
public interface IPaymentProviderAdapter
{
    Task<PaymentProviderResult> CreatePaymentAsync(CreatePaymentProviderRequest request, CancellationToken ct = default);
    Task<PaymentProviderResult> GetPaymentStatusAsync(GetPaymentStatusRequest request, CancellationToken ct = default);
    Task<RefundProviderResult> CreateRefundAsync(CreateRefundProviderRequest request, CancellationToken ct = default);
    Task<RefundProviderResult> GetRefundStatusAsync(GetRefundStatusRequest request, CancellationToken ct = default);
    Task<WebhookVerificationResult> VerifyAndParseWebhookAsync(PaymentWebhookPayload payload, CancellationToken ct = default);
}
