namespace Cinema.Application.Account.Queries.GetProfile;

public record UserProfileDto(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    DateTime? DateOfBirth,
    int LoyaltyPoints,
    string LoyaltyTier,
    int LoyaltyLifetimePoints,
    int LoyaltyYearPoints,
    int LoyaltyYearVisits,
    bool LoyaltyGoldUpgradeAvailable,
    string LoyaltyGoldUpgradeStatusReason = "not_eligible",
    IReadOnlyCollection<string>? LoyaltyPreviousMonthPendingGoldOrderIds = null,
    DateTimeOffset? LoyaltyGoldNextMonthStartsAt = null,
    string? LoyaltyGoldStatusDescription = null,
    string LoyaltyBirthdayGiftStatus = "unknown",
    int LoyaltyBirthdayRemaining = 0,
    string? LoyaltyBirthdayDescription = null
);
