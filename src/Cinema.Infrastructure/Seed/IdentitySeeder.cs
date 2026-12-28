using Cinema.Application.Common.Constants;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Seed;

public static class IdentitySeeder
{
    public static async Task SeedAsync(IServiceProvider sp, IConfiguration config, ILogger logger)
    {
        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var environment = sp.GetService<IHostEnvironment>();

        foreach (var roleName in Roles.All)
        {
            if (!await roleManager.RoleExistsAsync(roleName))
            {
                var roleResult = await roleManager.CreateAsync(new IdentityRole<Guid>(roleName));
                if (!roleResult.Succeeded)
                {
                    var errors = string.Join(", ", roleResult.Errors.Select(e => e.Description));
                    logger.LogError("Failed to create role {Role}: {Errors}", roleName, errors);
                    throw new Exception($"Failed to create role {roleName}: {errors}");
                }
            }
        }
        logger.LogInformation("All 5 S6 roles ensured...");

        var adminEmail = config["SeedAdmin:Email"] ?? Environment.GetEnvironmentVariable("SeedAdmin__Email") ?? Environment.GetEnvironmentVariable("SEED_ADMIN__EMAIL");
        var adminPassword = config["SeedAdmin:Password"] ?? Environment.GetEnvironmentVariable("SeedAdmin__Password") ?? Environment.GetEnvironmentVariable("SEED_ADMIN__PASSWORD");

        if (string.IsNullOrWhiteSpace(adminEmail) || string.IsNullOrWhiteSpace(adminPassword))
        {
            return;
        }

        if (environment?.IsProduction() == true &&
            adminEmail.Trim().EndsWith("@demo.example", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Demo accounts (@demo.example) are strictly forbidden in Production (S6 #23).");
        }

        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        if (adminUser == null)
        {
            adminUser = new User
            {
                UserName = adminEmail,
                Email = adminEmail,
                FirstName = "System",
                LastName = "Admin",
                EmailConfirmed = true
            };

            var createResult = await sp.GetRequiredService<CustomerRegistrationService>()
                .CreateAsync(adminUser, adminPassword, Roles.Admin);
            if (createResult.IsFailure)
            {
                logger.LogError("Failed to seed admin user: {Code}", createResult.Error.Code);
                throw new InvalidOperationException("Admin registration failed");
            }
        }

        if (!await userManager.IsInRoleAsync(adminUser, Roles.Admin))
        {
            var roleResult = await userManager.AddToRoleAsync(adminUser, Roles.Admin);
            if (!roleResult.Succeeded)
            {
                var errors = string.Join(", ", roleResult.Errors.Select(e => e.Description));
                logger.LogError("Failed to assign Admin role: {Errors}", errors);
                throw new Exception($"Failed to assign Admin role: {errors}");
            }
        }

        logger.LogInformation("Admin ensured...");
    }
}
