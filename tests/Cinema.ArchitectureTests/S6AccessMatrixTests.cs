using System.Reflection;
using Cinema.Api.Controllers;
using Cinema.Api.Controllers.Admin;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Cinema.ArchitectureTests;

public class S6AccessMatrixTests
{
    [Fact]
    public void S6_access_matrix_controller_attributes_enforce_exact_five_role_boundaries()
    {
        // Admin + Manager manage movies, halls, schedule, pricings
        AssertRoles(typeof(MoviesController), nameof(MoviesController.Create), ["Admin", "Manager"]);
        AssertRoles(typeof(HallsController), nameof(HallsController.Create), ["Admin", "Manager"]);
        AssertRoles(typeof(SessionsController), nameof(SessionsController.Create), ["Admin", "Manager"]);
        AssertRoles(typeof(SessionsController), nameof(SessionsController.Cancel), ["Admin", "Manager"]);
        AssertRoles(typeof(PricingsController), nameof(PricingsController.Create), ["Admin", "Manager"]);

        // Admin + Manager + Support view customer orders and initiate refunds
        AssertRoles(typeof(OrdersController), nameof(OrdersController.GetOrdersByUserId), ["Admin", "Manager", "Support"]);
        AssertRoles(typeof(OrdersController), nameof(OrdersController.CancelMyOrder), ["Admin", "Manager", "Support", "User"]);

        // Own purchases strictly require User role (staff without User cannot buy for themselves)
        AssertRoles(typeof(OrdersController), nameof(OrdersController.Reserve), ["User"]);
        AssertRoles(typeof(OrdersController), nameof(OrdersController.StartCheckout), ["User"]);
        AssertRoles(typeof(OrdersController), nameof(OrdersController.Create), ["User"]);
        AssertRoles(typeof(SeatsController), nameof(SeatsController.LockSeat), ["User"]);

        // Admin + Support view customer loyalty; ONLY Admin modifies points or compensates GOLD
        var adminLoyaltyClassAuth = typeof(AdminLoyaltyController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(adminLoyaltyClassAuth);
        AssertEquivalentRoles(["Admin", "Support"], adminLoyaltyClassAuth!.Roles);
        AssertRoles(typeof(AdminLoyaltyController), nameof(AdminLoyaltyController.ModifyPoints), ["Admin"]);
        AssertRoles(typeof(AdminLoyaltyController), nameof(AdminLoyaltyController.CompensateGoldLoss), ["Admin"]);

        // Admin + Manager + Controller validate tickets
        AssertRoles(typeof(TicketsController), nameof(TicketsController.ValidateTicket), ["Admin", "Manager", "Controller"]);

        // ONLY Admin manages roles, cinemas, and system configuration
        AssertRoles(typeof(UsersController), nameof(UsersController.ChangeRole), ["Admin"]);
        AssertRoles(typeof(UsersController), nameof(UsersController.SetRoles), ["Admin"]);
        AssertRoles(typeof(UsersController), nameof(UsersController.AssignCinemas), ["Admin"]);
        AssertRoles(typeof(CinemasController), nameof(CinemasController.Create), ["Admin"]);
        AssertRoles(typeof(RecoveryController), nameof(RecoveryController.Replay), ["Admin"]);
    }

    private static void AssertRoles(Type controllerType, string methodName, string[] expectedRoles)
    {
        var method = controllerType.GetMethod(methodName);
        Assert.NotNull(method);
        var attr = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        AssertEquivalentRoles(expectedRoles, attr!.Roles);
    }

    private static void AssertEquivalentRoles(string[] expectedRoles, string? actualRoles)
    {
        Assert.NotNull(actualRoles);
        var actual = actualRoles!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(r => r, StringComparer.Ordinal).ToArray();
        var expected = expectedRoles.OrderBy(r => r, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }
}
