using Cinema.Orders.Domain.Policies;

namespace Cinema.Application.Common.Settings;

public sealed class CheckoutPolicyOptions
{
    public const string SectionName = "CheckoutPolicy";

    public bool PrepareRewardSnapshots { get; set; }
    public int? LatePaymentGraceMinutes { get; set; } = CheckoutGracePolicy.DefaultGraceMinutes;
    public string PolicyVersion { get; set; } = CheckoutGracePolicy.DefaultPolicyVersion;
    public int MinimumLoyaltyPointsToRedeem { get; set; } = 75;

    public int ValidatedGraceMinutes()
    {
        CheckoutGracePolicy.ValidateGraceMinutes(LatePaymentGraceMinutes);
        return LatePaymentGraceMinutes!.Value;
    }
}
