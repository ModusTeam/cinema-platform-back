namespace Cinema.Domain.Entities;

public class StaffAuditLog
{
    public Guid Id { get; private set; }
    public Guid ActorUserId { get; private set; }
    public string Action { get; private set; } = null!;
    public string TargetEntityType { get; private set; } = null!;
    public string TargetEntityId { get; private set; } = null!;
    public string? DetailsJson { get; private set; }
    public DateTime OccurredAtUtc { get; private set; }

    private StaffAuditLog() { }

    public static StaffAuditLog Create(
        Guid actorUserId,
        string action,
        string targetEntityType,
        string targetEntityId,
        string? detailsJson = null,
        DateTime? occurredAtUtc = null)
        => new()
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            Action = action.Trim(),
            TargetEntityType = targetEntityType.Trim(),
            TargetEntityId = targetEntityId.Trim(),
            DetailsJson = detailsJson,
            OccurredAtUtc = occurredAtUtc ?? DateTime.UtcNow
        };
}
