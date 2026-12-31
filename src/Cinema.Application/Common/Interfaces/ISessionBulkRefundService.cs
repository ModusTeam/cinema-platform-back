namespace Cinema.Application.Common.Interfaces;

public sealed record SessionBulkRefundReport(
    Guid SessionId,
    int TotalOrders,
    int PendingCancelled,
    int PaidRefunded,
    int AlreadyTerminal,
    IReadOnlyList<Guid> ReconciliationRequiredOrderIds,
    IReadOnlyDictionary<Guid, string> FailedOrders);

public interface ISessionBulkRefundService
{
    Task<SessionBulkRefundReport> ProcessCancelledSessionAsync(Guid sessionId, Guid actorUserId, CancellationToken ct);
    Task<bool> RefreshSoldOutStatusAsync(Guid sessionId, CancellationToken ct);
}
