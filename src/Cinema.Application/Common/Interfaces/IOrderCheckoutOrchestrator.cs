using Cinema.Domain.Shared;

namespace Cinema.Application.Common.Interfaces;

public interface IOrderCheckoutOrchestrator
{
    Task ReconcileWebhookAsync(NormalizedPaymentWebhookEvent notification, CancellationToken ct);

    Task RecoverGoldCheckoutsAsync(CancellationToken ct);

    Task RecoverPendingPaymentsAsync(CancellationToken ct);

    Task RecoverPendingCompensationsAsync(CancellationToken ct);

    Task RecoverTechnicalRefundsAsync(CancellationToken ct);

    Task<Result<Guid>> CancelUncertainDebitAsync(Guid userId, Guid orderId, CancellationToken ct);

    Task<Result<Guid>> ProcessCheckoutAsync(
        Guid userId,
        Guid orderId,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        string paymentToken,
        CancellationToken ct,
        Guid? quoteId = null,
        string? idempotencyKey = null);

    Task<Result<Guid>> ProcessCheckoutAsync(
        Guid userId,
        Guid sessionId,
        List<Guid> seatIds,
        Guid orderId,
        bool applyGoldUpgrade,
        bool useLoyaltyPoints,
        string paymentToken,
        CancellationToken ct,
        Guid? quoteId = null,
        string? idempotencyKey = null);
}
