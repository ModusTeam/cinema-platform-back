using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public static class SessionIncidentTypes
{
    public const string EmergencyInterruption = "EMERGENCY_INTERRUPTION";
    public const string CinemaCancellation = "CINEMA_CANCELLATION";
}

public static class SessionIncidentResolutions
{
    public const string Pending = "PENDING";
    public const string Resumed = "RESUMED";
    public const string Cancelled = "CANCELLED";
}

/// <summary>
/// Persistent incident audit record for emergency interruptions and cinema-initiated cancellations (S5 #29–31 / T036).
/// </summary>
public sealed class SessionIncident
{
    private SessionIncident() { }

    public Guid Id { get; private set; }
    public EntityId<Session> SessionId { get; private set; }
    public string IncidentType { get; private set; } = string.Empty;
    public string Reason { get; private set; } = string.Empty;
    public Guid ActorUserId { get; private set; }
    public DateTime OccurredAtUtc { get; private set; }
    public DateTime? OriginalEndTimeUtc { get; private set; }
    public DateTime OriginalOccupancyEndTimeUtc { get; private set; }
    public string Resolution { get; private set; } = SessionIncidentResolutions.Pending;
    public DateTime? ResolvedAtUtc { get; private set; }
    public Guid? ResolvedByUserId { get; private set; }
    public DateTime? ResumedEndTimeUtc { get; private set; }
    public DateTime? ResumedOccupancyEndTimeUtc { get; private set; }

    public static SessionIncident Open(
        EntityId<Session> sessionId,
        string incidentType,
        string reason,
        Guid actorUserId,
        DateTime occurredAtUtc,
        DateTime? originalEndTimeUtc,
        DateTime originalOccupancyEndTimeUtc,
        string initialResolution = SessionIncidentResolutions.Pending)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("Incident reason is required.");

        return new SessionIncident
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            IncidentType = incidentType,
            Reason = reason.Trim(),
            ActorUserId = actorUserId,
            OccurredAtUtc = occurredAtUtc,
            OriginalEndTimeUtc = originalEndTimeUtc,
            OriginalOccupancyEndTimeUtc = originalOccupancyEndTimeUtc,
            Resolution = initialResolution,
            ResolvedAtUtc = initialResolution == SessionIncidentResolutions.Pending ? null : occurredAtUtc,
            ResolvedByUserId = initialResolution == SessionIncidentResolutions.Pending ? null : actorUserId
        };
    }

    public void ResolveResumed(Guid actorUserId, DateTime resolvedAtUtc, DateTime resumedEndTimeUtc, DateTime resumedOccupancyEndTimeUtc)
    {
        if (Resolution != SessionIncidentResolutions.Pending)
            throw new DomainException("Incident is already resolved.");

        Resolution = SessionIncidentResolutions.Resumed;
        ResolvedByUserId = actorUserId;
        ResolvedAtUtc = resolvedAtUtc;
        ResumedEndTimeUtc = resumedEndTimeUtc;
        ResumedOccupancyEndTimeUtc = resumedOccupancyEndTimeUtc;
    }

    public void ResolveCancelled(Guid actorUserId, DateTime resolvedAtUtc)
    {
        if (Resolution != SessionIncidentResolutions.Pending)
            throw new DomainException("Incident is already resolved.");

        Resolution = SessionIncidentResolutions.Cancelled;
        ResolvedByUserId = actorUserId;
        ResolvedAtUtc = resolvedAtUtc;
    }
}
