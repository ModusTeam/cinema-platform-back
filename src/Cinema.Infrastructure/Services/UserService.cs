using Cinema.Application.Common.Interfaces;
using Cinema.Application.Users.Dtos;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Infrastructure.Services;

public class UserService(
    UserManager<User> userManager,
    RoleManager<IdentityRole<Guid>> roleManager,
    IApplicationDbContext? context = null,
    IStaffAuditService? auditService = null,
    ICurrentUserService? currentUser = null) : IUserService
{
    public async Task<Result<List<UserDto>>> GetAllAsync(CancellationToken ct = default)
    {
        var users = await userManager.Users.AsNoTracking().ToListAsync(ct);
        var userDtos = new List<UserDto>();

        foreach (var user in users)
        {
            var roles = await userManager.GetRolesAsync(user);
            var mainRole = roles.FirstOrDefault() ?? "None";
            
            userDtos.Add(new UserDto(user.Id, user.Email!, user.FirstName ?? string.Empty, user.LastName ?? string.Empty, mainRole));
        }

        return Result.Success(userDtos);
    }

    public Task<Result> ChangeRoleAsync(Guid userId, string newRole)
        => SetRolesAsync(userId, [newRole], currentUser?.UserId);

    public async Task<Result> SetRolesAsync(
        Guid userId,
        IEnumerable<string> roles,
        Guid? actorUserId = null,
        CancellationToken ct = default)
    {
        var desiredRoles = roles
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (desiredRoles.Count == 0)
            return Result.Failure(new Error("Role.Invalid", "At least one role is required."));

        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user == null)
            return Result.Failure(new Error("User.NotFound", "User not found."));

        foreach (var role in desiredRoles)
        {
            if (!await roleManager.RoleExistsAsync(role))
                return Result.Failure(new Error("Role.Invalid", $"Role '{role}' does not exist."));
        }

        var currentRoles = await userManager.GetRolesAsync(user);
        if (currentRoles.Count == desiredRoles.Count &&
            currentRoles.All(r => desiredRoles.Contains(r, StringComparer.OrdinalIgnoreCase)))
        {
            return Result.Success();
        }

        if (currentRoles.Count > 0)
        {
            var removeResult = await userManager.RemoveFromRolesAsync(user, currentRoles);
            if (!removeResult.Succeeded)
                return Result.Failure(new Error("Identity.Error", "Failed to remove existing roles."));
        }

        var addResult = await userManager.AddToRolesAsync(user, desiredRoles);
        if (!addResult.Succeeded)
            return Result.Failure(new Error("Identity.Error", "Failed to assign new roles."));

        if (auditService is not null)
        {
            var actor = actorUserId ?? currentUser?.UserId ?? Guid.Empty;
            await auditService.RecordAsync(
                actor,
                "USER_ROLES_CHANGED",
                "User",
                userId.ToString(),
                new { previousRoles = currentRoles, newRoles = desiredRoles },
                ct);
        }

        return Result.Success();
    }

    public async Task<Result> AssignCinemasAsync(
        Guid userId,
        IEnumerable<Guid> cinemaIds,
        Guid? actorUserId = null,
        CancellationToken ct = default)
    {
        if (context is null)
            return Result.Failure(new Error("Cinema.Unavailable", "Database context unavailable."));

        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user == null)
            return Result.Failure(new Error("User.NotFound", "User not found."));

        var distinctIds = cinemaIds.Distinct().ToList();
        var entityIds = distinctIds.Select(id => new EntityId<CinemaVenue>(id)).ToList();
        if (entityIds.Count > 0)
        {
            var existingCount = await context.Cinemas.CountAsync(c => entityIds.Contains(c.Id) && c.IsActive, ct);
            if (existingCount != entityIds.Count)
                return Result.Failure(new Error("Cinema.NotFound", "One or more cinema locations do not exist."));
        }

        var existingAssignments = await context.UserCinemaAssignments
            .Where(a => a.UserId == userId)
            .ToListAsync(ct);

        var previousCinemaIds = existingAssignments.Select(a => a.CinemaId.Value).Order().ToList();
        context.UserCinemaAssignments.RemoveRange(existingAssignments);
        foreach (var cid in entityIds)
            context.UserCinemaAssignments.Add(UserCinemaAssignment.Create(userId, cid));

        await context.SaveChangesAsync(ct);

        if (auditService is not null)
        {
            var actor = actorUserId ?? currentUser?.UserId ?? Guid.Empty;
            await auditService.RecordAsync(
                actor,
                "USER_CINEMA_ASSIGNMENTS_CHANGED",
                "User",
                userId.ToString(),
                new { previousCinemaIds, newCinemaIds = distinctIds.Order().ToList() },
                ct);
        }

        return Result.Success();
    }
}