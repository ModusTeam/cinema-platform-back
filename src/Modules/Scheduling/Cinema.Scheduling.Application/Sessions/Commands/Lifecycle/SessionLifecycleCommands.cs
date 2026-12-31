using System.Data.Common;
using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Services;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Sessions.Commands.Lifecycle;

public sealed record StartSessionCommand(Guid SessionId) : IRequest<Result>;

public sealed record InterruptSessionCommand(Guid SessionId, string Reason) : IRequest<Result<Guid>>;

public sealed record ResumeSessionCommand(Guid SessionId, int DelayMinutes, string? Note = null) : IRequest<Result>;

public sealed record FinalizeInterruptedSessionCommand(Guid SessionId, string? Reason = null)
    : IRequest<Result<SessionBulkRefundReport>>;

public sealed record CancelSessionWithBulkRefundCommand(Guid SessionId, string Reason)
    : IRequest<Result<SessionBulkRefundReport>>;

public sealed record UpdateSessionSalesWindowCommand(Guid SessionId, DateTime SalesOpenAtUtc) : IRequest<Result>;

public sealed class StartSessionCommandHandler(
    IApplicationDbContext context,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null) : IRequestHandler<StartSessionCommand, Result>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<Result> Handle(StartSessionCommand request, CancellationToken ct)
        => SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            try
            {
                session.StartScreening(_clock.GetUtcNow().UtcDateTime);
                await context.SaveChangesAsync(token);
                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.InvalidTransition", ex.Message));
            }
        }, ct);
}

public sealed class InterruptSessionCommandHandler(
    IApplicationDbContext context,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null,
    IStaffAuditService? audit = null) : IRequestHandler<InterruptSessionCommand, Result<Guid>>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<Result<Guid>> Handle(InterruptSessionCommand request, CancellationToken ct)
    {
        Guid incidentId = Guid.Empty;
        var res = await SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            try
            {
                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                var actorId = currentUser?.UserId ?? Guid.Empty;
                session.Interrupt();

                var incident = SessionIncident.Open(
                    session.Id,
                    SessionIncidentTypes.EmergencyInterruption,
                    request.Reason,
                    actorId,
                    nowUtc,
                    session.EndTime,
                    session.OccupancyEndTime);
                incidentId = incident.Id;
                context.SessionIncidents.Add(incident);
                await context.SaveChangesAsync(token);

                if (audit is not null)
                {
                    await audit.RecordAsync(
                        actorId, "SESSION_INTERRUPTED", "Session", session.Id.Value.ToString(),
                        new { incidentId = incident.Id, reason = request.Reason }, token);
                }

                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.InvalidTransition", ex.Message));
            }
        }, ct);

        return res.IsSuccess ? Result.Success(incidentId) : Result.Failure<Guid>(res.Error);
    }
}

public sealed class ResumeSessionCommandHandler(
    IApplicationDbContext context,
    SessionSchedulingService schedulingService,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null,
    IStaffAuditService? audit = null) : IRequestHandler<ResumeSessionCommand, Result>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<Result> Handle(ResumeSessionCommand request, CancellationToken ct)
        => SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            if (request.DelayMinutes < 0 || request.DelayMinutes > 240)
                return Result.Failure(new Error("Session.InvalidDelay", "DelayMinutes must be between 0 and 240."));

            try
            {
                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                var baseEnd = session.EndTime ?? session.OccupancyEndTime;
                var newEnd = baseEnd.AddMinutes(request.DelayMinutes);
                var cleaning = session.CleaningMinutes ?? Session.DefaultCleaningMinutes;
                var newOccupancyEnd = newEnd.AddMinutes(cleaning);

                await schedulingService.ResumeInterruptedSessionAsync(session, newEnd, newOccupancyEnd, token);

                var openIncident = await context.SessionIncidents
                    .Where(i => i.SessionId == session.Id && i.Resolution == SessionIncidentResolutions.Pending)
                    .OrderByDescending(i => i.OccurredAtUtc)
                    .FirstOrDefaultAsync(token);
                var actorId = currentUser?.UserId ?? Guid.Empty;
                openIncident?.ResolveResumed(actorId, nowUtc, newEnd, newOccupancyEnd);

                await context.SaveChangesAsync(token);

                if (audit is not null)
                {
                    await audit.RecordAsync(
                        actorId, "SESSION_RESUMED", "Session", session.Id.Value.ToString(),
                        new { delayMinutes = request.DelayMinutes, newEndTimeUtc = newEnd, newOccupancyEndTimeUtc = newOccupancyEnd, note = request.Note }, token);
                }

                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.CannotResume", ex.Message));
            }
            catch (DbUpdateException ex) when (
                ex.InnerException is DbException { SqlState: "23P01" } ||
                (ex.InnerException?.Message.Contains("no_overlapping_sessions", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return Result.Failure(new Error("Session.Overlap", "Resumed screening overlaps with the next session in this hall."));
            }
        }, ct);
}

public sealed class FinalizeInterruptedSessionCommandHandler(
    IApplicationDbContext context,
    ISessionBulkRefundService bulkRefunds,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null,
    IStaffAuditService? audit = null) : IRequestHandler<FinalizeInterruptedSessionCommand, Result<SessionBulkRefundReport>>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<Result<SessionBulkRefundReport>> Handle(FinalizeInterruptedSessionCommand request, CancellationToken ct)
    {
        var actorId = currentUser?.UserId ?? Guid.Empty;
        var cancelResult = await SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            try
            {
                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                if (session.Status == SessionStatus.Interrupted)
                {
                    session.CancelFromInterruption();
                }
                else if (session.Status != SessionStatus.Cancelled)
                {
                    return Result.Failure(new Error("Session.InvalidTransition", $"Expected Interrupted or Cancelled session (actual: {session.Status})."));
                }

                var openIncident = await context.SessionIncidents
                    .Where(i => i.SessionId == session.Id && i.Resolution == SessionIncidentResolutions.Pending)
                    .OrderByDescending(i => i.OccurredAtUtc)
                    .FirstOrDefaultAsync(token);
                if (openIncident is not null)
                {
                    openIncident.ResolveCancelled(actorId, nowUtc);
                }
                else
                {
                    context.SessionIncidents.Add(SessionIncident.Open(
                        session.Id,
                        SessionIncidentTypes.EmergencyInterruption,
                        string.IsNullOrWhiteSpace(request.Reason) ? "Emergency termination confirmed" : request.Reason!,
                        actorId, nowUtc, session.EndTime, session.OccupancyEndTime,
                        SessionIncidentResolutions.Cancelled));
                }

                await context.SaveChangesAsync(token);

                if (audit is not null)
                {
                    await audit.RecordAsync(
                        actorId, "SESSION_EMERGENCY_CANCELLED", "Session", session.Id.Value.ToString(),
                        new { reason = request.Reason }, token);
                }

                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.CancelFailed", ex.Message));
            }
        }, ct);

        if (cancelResult.IsFailure)
            return Result.Failure<SessionBulkRefundReport>(cancelResult.Error);

        // Execute per-order bulk refunds outside the session write lock so each order commits independently.
        var report = await bulkRefunds.ProcessCancelledSessionAsync(request.SessionId, actorId, ct);
        return Result.Success(report);
    }
}

public sealed class CancelSessionWithBulkRefundCommandHandler(
    IApplicationDbContext context,
    ISessionBulkRefundService bulkRefunds,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null,
    IStaffAuditService? audit = null) : IRequestHandler<CancelSessionWithBulkRefundCommand, Result<SessionBulkRefundReport>>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<Result<SessionBulkRefundReport>> Handle(CancelSessionWithBulkRefundCommand request, CancellationToken ct)
    {
        var actorId = currentUser?.UserId ?? Guid.Empty;
        var cancelResult = await SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            try
            {
                var nowUtc = _clock.GetUtcNow().UtcDateTime;
                if (session.Status != SessionStatus.Cancelled)
                {
                    session.Cancel(nowUtc);
                    context.SessionIncidents.Add(SessionIncident.Open(
                        session.Id,
                        SessionIncidentTypes.CinemaCancellation,
                        request.Reason,
                        actorId, nowUtc, session.EndTime, session.OccupancyEndTime,
                        SessionIncidentResolutions.Cancelled));
                    await context.SaveChangesAsync(token);

                    if (audit is not null)
                    {
                        await audit.RecordAsync(
                            actorId, "SESSION_CINEMA_CANCELLED", "Session", session.Id.Value.ToString(),
                            new { reason = request.Reason }, token);
                    }
                }

                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.CancelFailed", ex.Message));
            }
        }, ct);

        if (cancelResult.IsFailure)
            return Result.Failure<SessionBulkRefundReport>(cancelResult.Error);

        var report = await bulkRefunds.ProcessCancelledSessionAsync(request.SessionId, actorId, ct);
        return Result.Success(report);
    }
}

public sealed class UpdateSessionSalesWindowCommandHandler(
    IApplicationDbContext context,
    TimeProvider? timeProvider = null,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null,
    IStaffAuditService? audit = null) : IRequestHandler<UpdateSessionSalesWindowCommand, Result>
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<Result> Handle(UpdateSessionSalesWindowCommand request, CancellationToken ct)
        => SessionLifecycleTransaction.ExecuteCommandAsync(context, request.SessionId, async (session, token) =>
        {
            if (session is null)
                return Result.Failure(new Error("Session.NotFound", "Session not found."));

            var accessError = await SessionAccessGuard.EnsureCinemaAccessAsync(context, session, currentUser, cinemaAccess, token);
            if (accessError is not null) return accessError;

            try
            {
                var hasTickets = await context.Tickets.AnyAsync(t =>
                    t.SessionId == session.Id &&
                    (t.TicketStatus == TicketStatus.Reserved || t.TicketStatus == TicketStatus.Valid || t.TicketStatus == TicketStatus.Used), token);

                session.ConfigureSalesWindow(request.SalesOpenAtUtc, _clock.GetUtcNow().UtcDateTime, hasTickets);
                await context.SaveChangesAsync(token);

                if (audit is not null)
                {
                    await audit.RecordAsync(
                        currentUser?.UserId ?? Guid.Empty, "SESSION_SALES_WINDOW_UPDATED", "Session", session.Id.Value.ToString(),
                        new { salesOpenAtUtc = request.SalesOpenAtUtc, status = session.Status.ToString() }, token);
                }

                return Result.Success();
            }
            catch (DomainException ex)
            {
                return Result.Failure(new Error("Session.Validation", ex.Message));
            }
        }, ct);
}

internal static class SessionAccessGuard
{
    public static async Task<Result?> EnsureCinemaAccessAsync(
        IApplicationDbContext context,
        Session session,
        ICurrentUserService? currentUser,
        ICinemaAccessService? cinemaAccess,
        CancellationToken ct)
    {
        if (currentUser is null || cinemaAccess is null || currentUser.IsInRole(Roles.Admin))
            return null;

        var cinemaId = await context.Halls.AsNoTracking()
            .Where(h => h.Id == session.HallId)
            .Select(h => h.CinemaId)
            .FirstOrDefaultAsync(ct);

        if (!await cinemaAccess.CanAccessCinemaAsync(currentUser.UserId, false, cinemaId, ct))
            return Result.Failure(new Error("Auth.ForbiddenCinema", "Staff member is not assigned to this cinema."));

        return null;
    }
}
