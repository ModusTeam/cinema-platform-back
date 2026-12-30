using System.Reflection;
using System.Threading.RateLimiting;
using Cinema.Api.Services;
using Cinema.Application;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Settings;
using Cinema.Booking.Application;
using Cinema.Booking.Infrastructure;
using Cinema.Catalog.Application;
using Cinema.Catalog.Infrastructure;
using Cinema.Infrastructure;
using Cinema.Infrastructure.Services;
using Cinema.Orders.Application;
using Cinema.Scheduling.Application;
using Cinema.Scheduling.Infrastructure;
using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.OutputCaching;

namespace Cinema.Api.Modules;

public static class DependencyInjection
{
    public const string SeatAvailabilityCachePolicy = "SeatAvailabilityNoCache";

    public static void ConfigureOutputCaching(OutputCacheOptions options)
    {
        options.AddBasePolicy(builder => builder.Expire(TimeSpan.FromSeconds(60)));
        options.AddPolicy(SeatAvailabilityCachePolicy, builder => builder.NoCache());
    }

    public static IServiceCollection AddWebServices(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        Mapster.TypeAdapterConfig.GlobalSettings.Scan(Assembly.GetExecutingAssembly());

        services.AddApplication();
        services.AddCatalogApplication();
        services.AddSchedulingApplication();
        services.AddBookingApplication();
        services.AddOrdersApplication();
        services.AddHostedService<CheckoutRecoveryWorker>();
        services.AddHostedService<NotificationDeliveryWorker>();
        services.AddInfrastructureServices(configuration, environmentName);
        services.AddCatalogInfrastructure(configuration);
        services.AddSchedulingInfrastructure();
        services.AddBookingInfrastructure();

        var appSettings = configuration.Get<ApplicationSettings>();
        if (appSettings != null)
            services.AddSingleton(appSettings);
        var allowedOrigins = configuration
            .GetSection("Cors:AllowedOrigins")
            .Get<string[]>() ?? Array.Empty<string>();
        
        services.AddControllers();
        services.AddScoped<Cinema.Api.Filters.ClientConfirmationFilter>();
        services.AddHttpContextAccessor();
        services.AddAuthorization(options =>
        {
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManageMovies, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManageHalls, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManageSchedule, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManagePricings, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.CancelSession, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.EmergencyInterruptSession, p => p.RequireRole("Admin", "Manager"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ViewCustomerOrders, p => p.RequireRole("Admin", "Manager", "Support"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.InitiateRefund, p => p.RequireRole("Admin", "Manager", "Support"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ViewCustomerLoyalty, p => p.RequireRole("Admin", "Support"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManualPointsAdjustment, p => p.RequireRole("Admin"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManualGoldCompensation, p => p.RequireRole("Admin"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ValidateTickets, p => p.RequireRole("Admin", "Manager", "Controller"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.ManageRoles, p => p.RequireRole("Admin"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.SystemConfiguration, p => p.RequireRole("Admin"));
            options.AddPolicy(Cinema.Application.Common.Constants.AuthPolicies.OwnPurchases, p => p.RequireRole("User"));
        });
        
        services.AddCors(options =>
        {
            options.AddPolicy("AllowClient", policy =>
            {
                policy.WithOrigins(
                        allowedOrigins
                    )
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();
            });
        });


        services.AddOutputCache(ConfigureOutputCaching);
        services.AddScoped<Cinema.Api.Filters.MovieCacheInvalidationFilter>();
        
        services.AddStackExchangeRedisOutputCache(options =>
        {
            options.Configuration = configuration.GetConnectionString("RedisConnection");
            options.InstanceName = "Cinema_OutputCache_";
        });

        services.AddMemoryCache();
        services.AddDataProtection();
        
        services.AddScoped<ICurrentUserService, CurrentUserService>();

        services.AddSingleton<TicketNotificationWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<TicketNotificationWorker>());
        services.AddSingleton<ITicketNotifier>(sp => sp.GetRequiredService<TicketNotificationWorker>());
        services.AddScoped<IAnalyticsService, AnalyticsService>();
        services.AddSignalR();

        services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        AutoReplenishment = true,
                        PermitLimit = 100,
                        Window = TimeSpan.FromMinutes(1)
                    }));

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });

        services.AddProblemDetails();
        services.AddExceptionHandler<Cinema.Api.Infrastructure.ExceptionHandling.ValidationExceptionHandler>();
        services.AddExceptionHandler<Cinema.Api.ExceptionHandlers.GlobalExceptionHandler>();
        services.AddEndpointsApiExplorer();
        services.AddSwaggerConfiguration();

        return services;
    }

    private static void AddSwaggerConfiguration(this IServiceCollection services)
    {
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "Cinema API",
                Version = "v1",
                Description = "Cinema Platform API"
            });
            
            c.CustomSchemaIds(type => type.ToString().Replace("+", "."));

            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Description = "JWT Authorization header using the Bearer scheme.",
                Name = "Authorization",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.Http,
                Scheme = "bearer"
            });

            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference
                        {
                            Type = ReferenceType.SecurityScheme,
                            Id = "Bearer"
                        }
                    },
                    new List<string>()
                }
            });
        });
    }
}
