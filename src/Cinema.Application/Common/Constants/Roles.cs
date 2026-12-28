namespace Cinema.Application.Common.Constants;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Manager = "Manager";
    public const string Support = "Support";
    public const string Controller = "Controller";
    public const string User = "User";

    public static readonly IReadOnlyList<string> All =
        [Admin, Manager, Support, Controller, User];

    public static readonly IReadOnlySet<string> StaffRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Admin, Manager, Support, Controller
    };

    public static bool IsStaffRole(string? role)
        => !string.IsNullOrWhiteSpace(role) && StaffRoles.Contains(role.Trim());

    public static bool IsPureServiceAccount(IEnumerable<string>? roles)
    {
        if (roles is null) return false;
        var list = roles.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        return list.Count > 0
            && list.Any(IsStaffRole)
            && !list.Any(r => string.Equals(r, User, StringComparison.OrdinalIgnoreCase));
    }
}

public static class AuthPolicies
{
    public const string ManageMovies = "ManageMovies";
    public const string ManageHalls = "ManageHalls";
    public const string ManageSchedule = "ManageSchedule";
    public const string ManagePricings = "ManagePricings";
    public const string CancelSession = "CancelSession";
    public const string EmergencyInterruptSession = "EmergencyInterruptSession";
    public const string ViewCustomerOrders = "ViewCustomerOrders";
    public const string InitiateRefund = "InitiateRefund";
    public const string ViewCustomerLoyalty = "ViewCustomerLoyalty";
    public const string ManualPointsAdjustment = "ManualPointsAdjustment";
    public const string ManualGoldCompensation = "ManualGoldCompensation";
    public const string ValidateTickets = "ValidateTickets";
    public const string ManageRoles = "ManageRoles";
    public const string SystemConfiguration = "SystemConfiguration";
    public const string OwnPurchases = "OwnPurchases";
}
