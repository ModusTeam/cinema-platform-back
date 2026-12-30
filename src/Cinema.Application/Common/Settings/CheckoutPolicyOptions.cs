using Cinema.Orders.Domain.Policies;

namespace Cinema.Application.Common.Settings;

public sealed class CheckoutPolicyOptions
{
    public const string SectionName = "CheckoutPolicy";
    public const string LegacyEconomyVersion = "legacy-v1";
    public const string TargetEconomyVersion = "target-v2";

    public bool RequireClientConfirmation { get; set; }
    public bool PrepareRewardSnapshots { get; set; }
    public int? LatePaymentGraceMinutes { get; set; } = CheckoutGracePolicy.DefaultGraceMinutes;
    public string PolicyVersion { get; set; } = CheckoutGracePolicy.DefaultPolicyVersion;
    public string EconomyVersion { get; set; } = LegacyEconomyVersion;
    public int MinimumLoyaltyPointsToRedeem { get; set; } = 75;
    public int OrdinaryRefundCutoffMinutes { get; set; } = 10;

    public bool IsTargetEconomyActive =>
        string.Equals(EconomyVersion, TargetEconomyVersion, StringComparison.OrdinalIgnoreCase);

    public int EffectiveMinimumLoyaltyPoints =>
        IsTargetEconomyActive ? Math.Min(MinimumLoyaltyPointsToRedeem, 25) : MinimumLoyaltyPointsToRedeem;

    public int EffectiveOrdinaryRefundCutoffMinutes =>
        IsTargetEconomyActive ? Math.Max(OrdinaryRefundCutoffMinutes, 60) : OrdinaryRefundCutoffMinutes;

    public int ValidatedGraceMinutes()
    {
        CheckoutGracePolicy.ValidateGraceMinutes(LatePaymentGraceMinutes);
        return LatePaymentGraceMinutes!.Value;
    }
}
