using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Services;

public class SessionSchedulingService(
    IApplicationDbContext context,
    IMovieInfoProvider movieProvider)
{
    public async Task<Session> ScheduleSessionAsync(
        EntityId<Hall> hallId,
        EntityId<Movie> movieId,
        EntityId<Pricing> pricingId,
        DateTime startTime,
        int cleaningTimeMinutes,
        CancellationToken ct,
        bool isLoyaltyPaymentAllowed = true,
        string eventType = "STANDARD",
        EntityId<Technology>? formatTechnologyId = null,
        EntityId<Language>? audioLanguageId = null,
        EntityId<Language>? subtitleLanguageId = null,
        int preShowMinutes = 0,
        DateTime? salesOpenAt = null,
        DateTime? nowUtc = null)
    {
        Session.ValidateTimingParameters(preShowMinutes, cleaningTimeMinutes);

        var durationMinutes = await movieProvider.GetDurationMinutesAsync(movieId, ct);
        if (durationMinutes == null)
            throw new DomainException("Movie not found.");

        // S5 #14–15: EndTime = StartTime + PreShowMinutes + MovieDurationMinutes; OccupancyEndTime = EndTime + CleaningMinutes.
        var sessionEndTime = startTime.AddMinutes(preShowMinutes + durationMinutes.Value);
        var occupyEndTime = sessionEndTime.AddMinutes(cleaningTimeMinutes);

        await ValidateSessionOverlapAsync(hallId, startTime, occupyEndTime, null, ct);

        return Session.Create(
            EntityId<Session>.New(),
            startTime,
            sessionEndTime,
            movieId,
            hallId,
            pricingId,
            isLoyaltyPaymentAllowed,
            eventType,
            occupancyEndTime: occupyEndTime,
            formatTechnologyId: formatTechnologyId,
            audioLanguageId: audioLanguageId,
            subtitleLanguageId: subtitleLanguageId,
            preShowMinutes: preShowMinutes,
            cleaningMinutes: cleaningTimeMinutes,
            movieDurationMinutes: durationMinutes.Value,
            salesOpenAt: salesOpenAt,
            nowUtc: nowUtc
        );
    }

    public async Task RescheduleSessionAsync(
        Session session,
        DateTime newStartTime,
        CancellationToken ct,
        EntityId<Hall>? newHallId = null,
        DateTime? nowUtc = null)
    {
        DateTime? newEndTime = session.EndTime is { } end
            ? newStartTime.Add(end - session.StartTime)
            : null;
        DateTime newOccupancyEndTime = newStartTime.Add(session.OccupancyEndTime - session.StartTime);
        var targetHallId = newHallId ?? session.HallId;

        await ValidateSessionOverlapAsync(targetHallId, newStartTime, newOccupancyEndTime, session.Id, ct);

        if (newHallId.HasValue && newHallId.Value != session.HallId)
            session.ChangeHall(newHallId.Value);

        session.Reschedule(newStartTime, newEndTime, newOccupancyEndTime, nowUtc);
    }

    /// <summary>
    /// S5 #31: Resumes an Interrupted session after re-validating shifted occupancy bounds against other sessions in the hall.
    /// </summary>
    public async Task ResumeInterruptedSessionAsync(
        Session session,
        DateTime newEndTimeUtc,
        DateTime newOccupancyEndTimeUtc,
        CancellationToken ct)
    {
        if (session.Status != SessionStatus.Interrupted)
            throw new DomainException($"Session must be Interrupted to resume (current: {session.Status}).");

        await ValidateSessionOverlapAsync(session.HallId, session.StartTime, newOccupancyEndTimeUtc, session.Id, ct);
        session.ResumeFromInterruption(newEndTimeUtc, newOccupancyEndTimeUtc);
    }

    private async Task ValidateSessionOverlapAsync(
        EntityId<Hall> hallId,
        DateTime start,
        DateTime end,
        EntityId<Session>? excludeSessionId,
        CancellationToken ct)
    {
        var query = context.Sessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s =>
                s.HallId == hallId &&
                s.Status != SessionStatus.Cancelled &&
                s.StartTime < end &&
                s.OccupancyEndTime > start);

        if (excludeSessionId != null)
            query = query.Where(s => s.Id != excludeSessionId);

        if (await query.AnyAsync(ct))
            throw new DomainException("Time slot overlaps with an existing session in this hall.");
    }
}
