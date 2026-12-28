using Cinema.Application.Common.Constants;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence;

public class ApplicationDbContextInitializer
{
    private readonly ILogger<ApplicationDbContextInitializer> _logger;
    private readonly ApplicationDbContext _context;
    private readonly RoleManager<IdentityRole<Guid>> _roleManager;
    private readonly UserManager<User> _userManager;
    private readonly CustomerRegistrationService _registration;
    private readonly IHostEnvironment? _environment;

    public ApplicationDbContextInitializer(
        ILogger<ApplicationDbContextInitializer> logger, 
        ApplicationDbContext context,
        UserManager<User> userManager,
        RoleManager<IdentityRole<Guid>> roleManager,
        CustomerRegistrationService registration,
        IHostEnvironment? environment = null)
    {
        _logger = logger;
        _context = context;
        _roleManager = roleManager;
        _userManager = userManager;
        _registration = registration;
        _environment = environment;
    }

    public async Task InitialiseAsync()
    {
        try
        {
            if (_context.Database.IsNpgsql())
            {
                await _context.Database.MigrateAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while initialising the database.");
            throw;
        }
    }

    public async Task SeedAsync()
    {
        try
        {
            await TrySeedAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while seeding the database.");
            throw;
        }
    }

    public async Task TrySeedAsync()
    {
        foreach (var role in Roles.All)
        {
            if (!await _roleManager.RoleExistsAsync(role))
            {
                await _roleManager.CreateAsync(new IdentityRole<Guid>(role));
            }
        }

        // S6 #23: demo/default credentials and sample data are strictly forbidden in Production.
        if (_environment?.IsProduction() == true)
        {
            _logger.LogWarning("Skipping development/demo seeding in Production environment (S6 #23).");
            return;
        }

        var adminEmail = "admin@cinema.com";
        var adminUser = await _userManager.FindByEmailAsync(adminEmail);

        if (adminUser == null)
        {
            _logger.LogInformation("Seeding Default Admin User...");
            
            var admin = new User
            {
                UserName = adminEmail,
                Email = adminEmail,
                FirstName = "System",
                LastName = "Admin",
                EmailConfirmed = true 
            };

            var result = await _registration.CreateAsync(admin, "Admin123!", Roles.Admin);
            if (result.IsFailure)
            {
                _logger.LogError("Failed to seed admin user: {Code}", result.Error.Code);
                throw new InvalidOperationException("Admin registration failed");
            }
        }

        if (!await _context.Movies.AnyAsync())
        {
            _logger.LogInformation("Seeding Cinema Data for Testing...");

            var movie = Movie.CreateManual(
                title: "Дюна: Частина друга", 
                description: "Фантастичний епік від Дені Вільнева", 
                durationMinutes: 166,
                releaseYear: 2024,
                status: MovieStatus.Active
            );
            _context.Movies.Add(movie);

            var hallId = EntityId<Hall>.New();
            var hall = Hall.Create(hallId, "IMAX Зал 1");
            _context.Halls.Add(hall);

            var standardSeatTypeId = EntityId<SeatType>.New();
            var standardSeatType = SeatType.New(standardSeatTypeId, "Standard", "Звичайне місце");
            
            var vipSeatTypeId = EntityId<SeatType>.New();
            var vipSeatType = SeatType.New(vipSeatTypeId, "VIP", "Диванчик для двох");
            
            _context.SeatTypes.AddRange(standardSeatType, vipSeatType);

            var seat1 = Seat.New(EntityId<Seat>.New(), "1", 1, 1, 1, SeatStatus.Active, hallId, standardSeatTypeId);
            var seat2 = Seat.New(EntityId<Seat>.New(), "1", 2, 1, 2, SeatStatus.Active, hallId, standardSeatTypeId);
            var seat3 = Seat.New(EntityId<Seat>.New(), "2", 1, 2, 1, SeatStatus.Active, hallId, vipSeatTypeId);
            
            hall.ApplyLayout([seat1, seat2, seat3]);

            var pricingId = EntityId<Pricing>.New();
            var pricing = Pricing.New(pricingId, "Стандартна ціна (Вечір)");
            _context.Pricings.Add(pricing);

            var pricingItemStandard = PricingItem.New(EntityId<PricingItem>.New(), 150m, pricingId, standardSeatTypeId, null, null, null);
            var pricingItemVip = PricingItem.New(EntityId<PricingItem>.New(), 300m, pricingId, vipSeatTypeId, null, null, null);
            _context.PricingItems.AddRange(pricingItemStandard, pricingItemVip);

            var sessionId = EntityId<Session>.New();
            var startTime = DateTime.UtcNow.AddDays(1).AddHours(18);
            var endTime = startTime.AddMinutes(movie.DurationMinutes);
            
            var session = Session.Create(sessionId, startTime, endTime, movie.Id, hallId, pricingId,
                occupancyEndTime: endTime.AddMinutes(15));
            _context.Sessions.Add(session);

            await _context.SaveChangesAsync(CancellationToken.None);
            
            _logger.LogInformation("Cinema test data seeded successfully");
            _logger.LogInformation("Session ID: {SessionId}", session.Id.Value);
            _logger.LogInformation("Seat 1 (Standard 150 UAH): {SeatId}", seat1.Id.Value);
            _logger.LogInformation("Seat 2 (Standard 150 UAH): {SeatId}", seat2.Id.Value);
            _logger.LogInformation("Seat 3 (VIP 300 UAH): {SeatId}", seat3.Id.Value);
        }
    }
}
