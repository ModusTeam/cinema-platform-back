using Cinema.Domain.Common;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public class Session
{
    public const int DefaultPreShowMinutes = 10;
    public const int MinPreShowMinutes = 0;
    public const int MaxPreShowMinutes = 30;

    public const int DefaultCleaningMinutes = 15;
    public const int MinCleaningMinutes = 5;
    public const int MaxCleaningMinutes = 60;

    public const int DefaultStandardSalesWindowDays = 14;
    public const int DefaultPremiereSalesWindowDays = 30;

    public EntityId<Session> Id { get; }

    public DateTime StartTime { get; private set; }
    // Unknown for sessions persisted before screening/occupancy were separated.
    public DateTime? EndTime { get; private set; }
    public DateTime OccupancyEndTime { get; private set; }
    public SessionStatus Status { get; private set; }

    // S5 timing & sales window fields (D3 nullable for legacy persisted rows).
    public int? PreShowMinutes { get; private set; }
    public int? CleaningMinutes { get; private set; }
    public int? MovieDurationMinutes { get; private set; }
    public DateTime? SalesOpenAt { get; private set; }

    public EntityId<Movie> MovieId { get; private set; }
    public Movie? Movie { get; private set; }

    public EntityId<Hall> HallId { get; private set; }
    public Hall? Hall { get; private set; }

    public EntityId<Pricing> PricingId { get; private set; }
    public Pricing? Pricing { get; private set; }

    public bool IsLoyaltyPaymentAllowed { get; private set; } = true;

    public string EventType { get; private set; } = "STANDARD";

    // S2 nullable references (null preserved for historical sessions per D3).
    public EntityId<Technology>? FormatTechnologyId { get; private set; }
    public Technology? FormatTechnology { get; private set; }

    public EntityId<Language>? AudioLanguageId { get; private set; }
    public Language? AudioLanguage { get; private set; }

    public EntityId<Language>? SubtitleLanguageId { get; private set; }
    public Language? SubtitleLanguage { get; private set; }

    private Session(
        EntityId<Session> id,
        DateTime startTime,
        DateTime? endTime,
        DateTime occupancyEndTime,
        SessionStatus status,
        EntityId<Movie> movieId,
        EntityId<Hall> hallId,
        EntityId<Pricing> pricingId,
        bool isLoyaltyPaymentAllowed,
        string eventType = "STANDARD",
        EntityId<Technology>? formatTechnologyId = null,
        EntityId<Language>? audioLanguageId = null,
        EntityId<Language>? subtitleLanguageId = null,
        int? preShowMinutes = null,
        int? cleaningMinutes = null,
        int? movieDurationMinutes = null,
        DateTime? salesOpenAt = null)
    {
        Id = id;
        StartTime = startTime;
        EndTime = endTime;
        OccupancyEndTime = occupancyEndTime;
        Status = status;
        MovieId = movieId;
        HallId = hallId;
        PricingId = pricingId;
        IsLoyaltyPaymentAllowed = isLoyaltyPaymentAllowed;
        EventType = eventType;
        FormatTechnologyId = formatTechnologyId;
        AudioLanguageId = audioLanguageId;
        SubtitleLanguageId = subtitleLanguageId;
        PreShowMinutes = preShowMinutes;
        CleaningMinutes = cleaningMinutes;
        MovieDurationMinutes = movieDurationMinutes;
        SalesOpenAt = salesOpenAt;
    }

    public static DateTime ComputeDefaultSalesOpenAt(DateTime startTimeUtc, string? eventType)
    {
        var days = string.Equals(eventType?.Trim(), "PREMIERE", StringComparison.OrdinalIgnoreCase)
            ? DefaultPremiereSalesWindowDays
            : DefaultStandardSalesWindowDays;
        return startTimeUtc.AddDays(-days);
    }

    public static void ValidateTimingParameters(int preShowMinutes, int cleaningMinutes)
    {
        if (preShowMinutes < MinPreShowMinutes || preShowMinutes > MaxPreShowMinutes)
            throw new DomainException($"PreShowMinutes must be between {MinPreShowMinutes} and {MaxPreShowMinutes}.");
        if (cleaningMinutes < MinCleaningMinutes || cleaningMinutes > MaxCleaningMinutes)
            throw new DomainException($"CleaningMinutes must be between {MinCleaningMinutes} and {MaxCleaningMinutes}.");
    }

    public static Session Create(
        EntityId<Session> id,
        DateTime startTime,
        DateTime endTime,
        EntityId<Movie> movieId,
        EntityId<Hall> hallId,
        EntityId<Pricing> pricingId,
        bool isLoyaltyPaymentAllowed = true,
        string eventType = "STANDARD",
        DateTime? occupancyEndTime = null,
        EntityId<Technology>? formatTechnologyId = null,
        EntityId<Language>? audioLanguageId = null,
        EntityId<Language>? subtitleLanguageId = null,
        int? preShowMinutes = null,
        int? cleaningMinutes = null,
        int? movieDurationMinutes = null,
        DateTime? salesOpenAt = null,
        DateTime? nowUtc = null)
    {
        var clock = nowUtc ?? DateTime.UtcNow;
        if (startTime < clock)
            throw new DomainException("Cannot create a session in the past.");

        if (endTime <= startTime)
            throw new DomainException("Session end time must be after start time.");

        DateTime occupiedUntil = occupancyEndTime ?? endTime;
        if (occupiedUntil < endTime)
            throw new DomainException("Hall occupancy cannot end before the screening.");

        if (preShowMinutes.HasValue && (preShowMinutes.Value < MinPreShowMinutes || preShowMinutes.Value > MaxPreShowMinutes))
            throw new DomainException($"PreShowMinutes must be between {MinPreShowMinutes} and {MaxPreShowMinutes}.");

        if (cleaningMinutes.HasValue && (cleaningMinutes.Value < MinCleaningMinutes || cleaningMinutes.Value > MaxCleaningMinutes))
            throw new DomainException($"CleaningMinutes must be between {MinCleaningMinutes} and {MaxCleaningMinutes}.");

        if (movieDurationMinutes.HasValue && movieDurationMinutes.Value <= 0)
            throw new DomainException("MovieDurationMinutes must be positive.");

        var initialStatus = salesOpenAt.HasValue && salesOpenAt.Value <= clock
            ? SessionStatus.OpenForSales
            : SessionStatus.Scheduled;

        return new Session(
            id,
            startTime,
            endTime,
            occupiedUntil,
            initialStatus,
            movieId,
            hallId,
            pricingId,
            isLoyaltyPaymentAllowed,
            eventType,
            formatTechnologyId,
            audioLanguageId,
            subtitleLanguageId,
            preShowMinutes,
            cleaningMinutes,
            movieDurationMinutes,
            salesOpenAt
        );
    }

    /// <summary>
    /// Creates a controlled historical session strictly for deterministic demo/audit replay (S5 / T030 / T039).
    /// Enforces all S5 duration and interval invariants using the supplied historical reference time.
    /// </summary>
    public static Session CreateHistorical(
        EntityId<Session> id,
        DateTime startTimeUtc,
        int movieDurationMinutes,
        int preShowMinutes,
        int cleaningMinutes,
        SessionStatus terminalOrCurrentStatus,
        EntityId<Movie> movieId,
        EntityId<Hall> hallId,
        EntityId<Pricing> pricingId,
        bool isLoyaltyPaymentAllowed,
        string eventType,
        EntityId<Technology>? formatTechnologyId,
        EntityId<Language>? audioLanguageId,
        EntityId<Language>? subtitleLanguageId,
        DateTime? salesOpenAt = null)
    {
        ValidateTimingParameters(preShowMinutes, cleaningMinutes);
        if (movieDurationMinutes <= 0)
            throw new DomainException("MovieDurationMinutes must be positive.");

        var endTime = startTimeUtc.AddMinutes(preShowMinutes + movieDurationMinutes);
        var occupancyEnd = endTime.AddMinutes(cleaningMinutes);
        var openAt = salesOpenAt ?? ComputeDefaultSalesOpenAt(startTimeUtc, eventType);

        return new Session(
            id,
            startTimeUtc,
            endTime,
            occupancyEnd,
            terminalOrCurrentStatus,
            movieId,
            hallId,
            pricingId,
            isLoyaltyPaymentAllowed,
            eventType,
            formatTechnologyId,
            audioLanguageId,
            subtitleLanguageId,
            preShowMinutes,
            cleaningMinutes,
            movieDurationMinutes,
            openAt);
    }

    public bool CanAcceptNewSales(DateTime nowUtc)
    {
        if (Status is SessionStatus.Cancelled or SessionStatus.Ended or SessionStatus.SoldOut
            or SessionStatus.InProgress or SessionStatus.Interrupted)
            return false;

        if (nowUtc >= StartTime)
            return false;

        if (SalesOpenAt.HasValue && nowUtc < SalesOpenAt.Value)
            return false;

        return true;
    }

    public void ConfigureSalesWindow(DateTime newSalesOpenAtUtc, DateTime nowUtc, bool hasSoldOrReservedTickets = false)
    {
        if (Status is SessionStatus.Cancelled or SessionStatus.Ended or SessionStatus.InProgress or SessionStatus.Interrupted)
            throw new DomainException($"Cannot change sales window for a session in {Status} status.");
        if (newSalesOpenAtUtc >= StartTime)
            throw new DomainException("SalesOpenAt must be strictly before StartTime.");

        SalesOpenAt = newSalesOpenAtUtc;
        if (newSalesOpenAtUtc <= nowUtc && Status == SessionStatus.Scheduled && nowUtc < StartTime)
            Status = SessionStatus.OpenForSales;
        else if (newSalesOpenAtUtc > nowUtc && Status == SessionStatus.OpenForSales && !hasSoldOrReservedTickets)
            Status = SessionStatus.Scheduled;
    }

    public void OpenSales(DateTime nowUtc)
    {
        if (Status == SessionStatus.OpenForSales) return;
        if (Status != SessionStatus.Scheduled)
            throw new DomainException($"Cannot open sales for session in {Status} status.");
        if (nowUtc >= StartTime)
            throw new DomainException("Cannot open sales after session start.");
        if (SalesOpenAt.HasValue && nowUtc < SalesOpenAt.Value)
            throw new DomainException("Sales window has not opened yet.");
        Status = SessionStatus.OpenForSales;
    }

    public void MarkSoldOut()
    {
        if (Status == SessionStatus.SoldOut) return;
        if (Status is not (SessionStatus.Scheduled or SessionStatus.OpenForSales))
            throw new DomainException($"Cannot mark session SoldOut from {Status} status.");
        Status = SessionStatus.SoldOut;
    }

    public void ReopenSalesIfBeforeStart(DateTime nowUtc)
    {
        if (Status == SessionStatus.SoldOut && nowUtc < StartTime)
            Status = SessionStatus.OpenForSales;
    }

    public void StartScreening(DateTime nowUtc)
    {
        if (Status == SessionStatus.InProgress) return;
        if (Status is not (SessionStatus.Scheduled or SessionStatus.OpenForSales or SessionStatus.SoldOut))
            throw new DomainException($"Cannot start screening from {Status} status.");
        if (nowUtc < StartTime)
            throw new DomainException("Cannot start screening before StartTime.");
        Status = SessionStatus.InProgress;
    }

    public void Interrupt()
    {
        if (Status == SessionStatus.Interrupted) return;
        if (Status != SessionStatus.InProgress)
            throw new DomainException($"Emergency interruption requires InProgress status (current: {Status}).");
        Status = SessionStatus.Interrupted;
    }

    public void ResumeFromInterruption(DateTime newEndTimeUtc, DateTime newOccupancyEndTimeUtc)
    {
        if (Status != SessionStatus.Interrupted)
            throw new DomainException($"Cannot resume session from {Status} status.");
        if (newEndTimeUtc <= StartTime || newOccupancyEndTimeUtc < newEndTimeUtc)
            throw new DomainException("Resumed session end and occupancy boundaries are invalid.");

        EndTime = newEndTimeUtc;
        OccupancyEndTime = newOccupancyEndTimeUtc;
        Status = SessionStatus.InProgress;
    }

    public void CancelFromInterruption()
    {
        if (Status == SessionStatus.Cancelled) return;
        if (Status != SessionStatus.Interrupted)
            throw new DomainException($"Final emergency cancellation requires Interrupted status (current: {Status}).");
        Status = SessionStatus.Cancelled;
    }

    public void UpdateScreeningMetadata(
        EntityId<Technology>? formatTechnologyId,
        EntityId<Language>? audioLanguageId,
        EntityId<Language>? subtitleLanguageId)
    {
        FormatTechnologyId = formatTechnologyId;
        AudioLanguageId = audioLanguageId;
        SubtitleLanguageId = subtitleLanguageId;
    }

    public void ChangeHall(EntityId<Hall> newHallId)
    {
        if (Status == SessionStatus.Cancelled)
            throw new DomainException("Cannot change hall for a cancelled session.");
        if (Status is SessionStatus.Ended or SessionStatus.InProgress or SessionStatus.Interrupted || StartTime <= DateTime.UtcNow)
            throw new DomainException("Cannot change hall for a session that has already started.");
        HallId = newHallId;
    }

    public bool TryComplete(DateTime cutoffUtc)
    {
        if (cutoffUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("UTC cutoff required", nameof(cutoffUtc));
        // Interrupted (6), Cancelled (3), and Ended (4) MUST NEVER auto-complete.
        if (Status is not (SessionStatus.Scheduled or SessionStatus.OpenForSales or SessionStatus.SoldOut or SessionStatus.InProgress) ||
            EndTime is not { } end || end > cutoffUtc) return false;
        Status = SessionStatus.Ended;
        return true;
    }

    public void SetLoyaltyPaymentAllowed(bool isAllowed)
    {
        IsLoyaltyPaymentAllowed = isAllowed;
    }

    public void Cancel(DateTime cancellationTime)
    {
        if (Status == SessionStatus.Cancelled) return;

        if (Status == SessionStatus.Ended)
            throw new DomainException("Cannot cancel a session that has already ended.");

        if (Status == SessionStatus.Interrupted)
        {
            Status = SessionStatus.Cancelled;
            return;
        }

        if (Status == SessionStatus.InProgress || StartTime <= cancellationTime)
            throw new DomainException("Cannot cancel a session that has already started.");

        Status = SessionStatus.Cancelled;
    }

    public void Reschedule(DateTime newStartTime, DateTime? newEndTime, DateTime? newOccupancyEndTime = null, DateTime? nowUtc = null)
    {
        var clock = nowUtc ?? DateTime.UtcNow;
        if (Status == SessionStatus.Cancelled)
            throw new DomainException("Cannot reschedule a cancelled session.");

        if (Status is SessionStatus.Ended or SessionStatus.InProgress or SessionStatus.Interrupted || StartTime <= clock)
            throw new DomainException("Cannot reschedule a session that has already started.");

        if (newStartTime < clock)
            throw new DomainException("Cannot reschedule to the past.");

        DateTime occupiedUntil = newOccupancyEndTime ?? newEndTime
            ?? throw new DomainException("Hall occupancy end is required.");
        if (occupiedUntil <= newStartTime || newEndTime <= newStartTime || occupiedUntil < newEndTime ||
            (EndTime.HasValue && !newEndTime.HasValue))
            throw new DomainException("New end time must be greater than start time.");

        if (SalesOpenAt.HasValue)
        {
            var delta = newStartTime - StartTime;
            SalesOpenAt = SalesOpenAt.Value.Add(delta);
        }

        StartTime = newStartTime;
        EndTime = newEndTime;
        OccupancyEndTime = occupiedUntil;
        if (Status == SessionStatus.SoldOut)
            Status = SessionStatus.OpenForSales;
    }
}
