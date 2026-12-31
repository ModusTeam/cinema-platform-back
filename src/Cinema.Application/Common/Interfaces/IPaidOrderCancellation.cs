using Cinema.Domain.Shared;

namespace Cinema.Application.Common.Interfaces;

public interface IPaidOrderCancellation
{
    Task<Result> CancelAsync(Guid orderId, Guid? actorId, bool isAdmin, CancellationToken ct);
    Task<Result> CancelForSessionIncidentAsync(Guid orderId, Guid actorId, bool allowUsedTickets, CancellationToken ct)
        => CancelAsync(orderId, actorId, isAdmin: true, ct);
}
