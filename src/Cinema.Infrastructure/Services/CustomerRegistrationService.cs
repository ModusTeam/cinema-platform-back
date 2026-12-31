using Cinema.Application.Common.Constants;
using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using Microsoft.AspNetCore.Identity;

namespace Cinema.Infrastructure.Services;

// API registration and admin/demo seed paths share the same all-or-none operation.
// Per S6 #10: pure service accounts (without Roles.User) never emit CustomerFacts or create Loyalty profiles.
public sealed class CustomerRegistrationService(UserManager<User> users, CustomerFactsWriter facts)
{
    public Task<Result> CreateAsync(User user, string password, string role, CancellationToken ct = default)
        => CreateWithRolesAsync(user, password, [role], ct);

    public async Task<Result> CreateWithRolesAsync(
        User user,
        string password,
        IEnumerable<string> roles,
        CancellationToken ct = default,
        DateTime? registeredAtUtc = null)
    {
        if (user.Id == Guid.Empty) user.Id = Guid.NewGuid();
        var roleList = roles.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (roleList.Count == 0)
            return Result.Failure(new Error("Identity.RegisterFailed", "At least one role is required."));

        bool isPureService = Roles.IsPureServiceAccount(roleList);
        if (isPureService)
        {
            user.CreatedAt = registeredAtUtc ?? DateTime.UtcNow;
            IdentityResult created = await users.CreateAsync(user, password);
            if (!created.Succeeded) return Failure(created);
            foreach (var role in roleList)
            {
                IdentityResult assigned = await users.AddToRoleAsync(user, role);
                if (!assigned.Succeeded) return Failure(assigned);
            }
            return Result.Success();
        }

        return await facts.ExecuteAsync(user.Id, async token =>
        {
            user.RecordRegistration(registeredAtUtc ?? DateTime.UtcNow);
            // Identity saves internally; stage history before its first SaveChanges.
            await facts.StageAsync(user, Guid.NewGuid(), "Registered", token);
            IdentityResult created = await users.CreateAsync(user, password);
            if (!created.Succeeded) return Failure(created);
            foreach (var role in roleList)
            {
                IdentityResult assigned = await users.AddToRoleAsync(user, role);
                if (!assigned.Succeeded) return Failure(assigned);
            }
            return Result.Success();
        }, ct);
    }

    private static Result Failure(IdentityResult result) => Result.Failure(new Error(
        "Identity.RegisterFailed", string.Join(", ", result.Errors.Select(error => error.Description))));
}
