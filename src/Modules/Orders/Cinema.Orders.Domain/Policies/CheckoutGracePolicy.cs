using Cinema.Domain.Entities;
using Cinema.Domain.Enums;

namespace Cinema.Orders.Domain.Policies;

/// <summary>
/// Authoritative D6 time-boundary rules for payment start and ticket issuance.
/// Uses CinemaPlatform UTC clock and screening EndTime (never OccupancyEndTime).
/// </summary>
public static class CheckoutGracePolicy
{
    public const int DefaultGraceMinutes = 10;
    public const int MinGraceMinutes = 0;
    public const int MaxGraceMinutes = 30;
    public const string DefaultPolicyVersion = "d6-v1";

    public static void ValidateGraceMinutes(int? graceMinutes)
    {
        if (graceMinutes is null)
            throw new InvalidOperationException("CheckoutPolicy:LatePaymentGraceMinutes must be configured.");
        if (graceMinutes.Value < MinGraceMinutes || graceMinutes.Value > MaxGraceMinutes)
            throw new ArgumentOutOfRangeException(
                nameof(graceMinutes),
                graceMinutes,
                $"Late payment grace must be between {MinGraceMinutes} and {MaxGraceMinutes} minutes inclusive.");
    }

    public static bool CanStartPayment(Session session, DateTime nowUtc)
    {
        if (session.Status is SessionStatus.Cancelled or SessionStatus.Ended or SessionStatus.InProgress or SessionStatus.Interrupted)
            return false;
        return nowUtc < session.StartTime;
    }

    public static bool CanIssueTickets(
        Session session,
        int frozenGraceMinutes,
        DateTime paymentStartedAtUtc,
        DateTime nowUtc)
    {
        ValidateGraceMinutes(frozenGraceMinutes);

        if (session.Status is SessionStatus.Cancelled or SessionStatus.Ended or SessionStatus.Interrupted)
            return false;

        // Payment must have started strictly before StartTime.
        if (paymentStartedAtUtc >= session.StartTime)
            return false;

        // Screening EndTime (never OccupancyEndTime) is always a strict upper bound.
        if (session.EndTime is { } endTime && nowUtc >= endTime)
            return false;

        // Grace = 0 disables the grace period: issuance requires now < StartTime.
        if (frozenGraceMinutes == 0)
            return nowUtc < session.StartTime;

        // Positive grace uses inclusive upper bound: now <= StartTime + grace.
        return nowUtc <= session.StartTime.AddMinutes(frozenGraceMinutes);
    }
}
