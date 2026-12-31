namespace Cinema.Application.Common.Interfaces;

public interface IStaffAuditService
{
    Task RecordAsync(
        Guid actorUserId,
        string action,
        string targetEntityType,
        string targetEntityId,
        object? details = null,
        CancellationToken ct = default);
}
