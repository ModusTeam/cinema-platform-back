using System.Text;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Settings;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Messaging.Consumers;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using Cinema.Application.Common.Contracts;
using Hangfire;
using Hangfire.PostgreSql;
using MassTransit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using StackExchange.Redis;
using Cinema.Infrastructure.Grpc.Loyalty;
using Grpc.Net.Client;


namespace Cinema.Infrastructure;

public static class ConfigureInfrastructureServices
{
    public static IServiceCollection AddInfrastructureServices(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        services
            .AddTransient<ITicketGenerator, QuestPdfTicketGenerator>()
            .AddPersistence(configuration)
            .AddAuthenticationAndIdentity(configuration)
            .AddMessaging(configuration, environmentName)
            .AddBackgroundJobs(configuration)
            .AddExternalServices(configuration)
            .AddDomainServices(configuration, environmentName);

        return services;
    }

    private static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var dbConnectionString = configuration.GetConnectionString("DefaultConnection");
        var redisConnectionString = configuration.GetConnectionString("RedisConnection");

        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var options = ConfigurationOptions.Parse(redisConnectionString!);
            options.AbortOnConnectFail = false;
            return ConnectionMultiplexer.Connect(options);
        });

        services.AddSignalR()
            .AddStackExchangeRedis(redisConnectionString ?? string.Empty, options => {
                options.Configuration.ChannelPrefix = RedisChannel.Literal("CinemaPlatform");
            });
        
        services.AddStackExchangeRedisCache(options =>
        {
            options.Configuration = redisConnectionString;
            options.InstanceName = "Cinema_";
        });

        var dataSource = DatabaseContextConfiguration.CreateDataSource(dbConnectionString!);
        services.AddSingleton(dataSource);

        services.AddScoped<Cinema.Infrastructure.Persistence.Interceptors.DispatchDomainEventsInterceptor>();
        services.AddScoped<IPostCommitDomainEventDispatcher>(sp =>
            sp.GetRequiredService<Cinema.Infrastructure.Persistence.Interceptors.DispatchDomainEventsInterceptor>());
        services.AddScoped<ApplicationDbContextInitializer>();

        services.AddDbContext<ApplicationDbContext>((sp, options) =>
        {
            options.AddInterceptors(sp.GetRequiredService<Cinema.Infrastructure.Persistence.Interceptors.DispatchDomainEventsInterceptor>());

            DatabaseContextConfiguration.Configure(options, dataSource);
        });

        services.AddScoped<SessionCompletionService>();
        services.AddSingleton<SessionCompletionJob>();
        services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IPaidOrderCancellation, PaidOrderCancellation>();
        services.AddScoped<ISessionBulkRefundService, SessionBulkRefundService>();

        return services;
    }

    private static IServiceCollection AddAuthenticationAndIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JwtSettings>()
            .Bind(configuration.GetSection(JwtSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddIdentityCore<User>(options =>
            {
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequiredLength = 6;
                options.User.RequireUniqueEmail = true;
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();

        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                var jwtSettings = configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
                                  ?? throw new InvalidOperationException("JwtSettings are not configured");

                options.SaveToken = true;
                options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtSettings.Issuer,
                    ValidAudience = jwtSettings.Audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.Secret)),
                    // Ensure ASP.NET Core maps the JWT 'role' claim to ClaimTypes.Role
                    // so [Authorize(Roles = "Admin")] works correctly.
                    RoleClaimType = System.Security.Claims.ClaimTypes.Role,
                    NameClaimType = System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub
                };
            });

        services.AddAuthorization();

        return services;
    }

    private static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        services.Configure<SmtpSettings>(configuration.GetSection(SmtpSettings.SectionName));
        services.AddTransient<IEmailService, SmtpEmailService>();
        services.AddTransient<Cinema.Application.Common.Notifications.INotificationEmailSender>(provider =>
            new SmtpNotificationEmailSender(
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SmtpSettings>>(), environmentName));
        services.AddScoped<Cinema.Application.Common.Notifications.INotificationDeliveryService, NotificationDeliveryService>();

        services.AddOptions<FrontendSettings>()
            .Bind(configuration.GetSection(FrontendSettings.SectionName))
            .ValidateDataAnnotations();

        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<ApplicationDbContext>(outbox =>
            {
                outbox.UsePostgres();
                outbox.UseBusOutbox();
            });
            x.AddConsumer<TicketPurchasedConsumer, TicketPurchasedConsumerDefinition>();

            x.AddConsumer<TierUpgradedConsumer>();

            x.AddConsumer<PointsExpiringConsumer>();

            x.UsingRabbitMq((context, cfg) =>
            {
                var rabbitHost = configuration["RabbitMq:Host"];
                var rabbitUser = configuration["RabbitMq:Username"];
                var rabbitPass = configuration["RabbitMq:Password"];
                var rabbitVHost = configuration["RabbitMq:VirtualHost"];

                if (string.IsNullOrEmpty(rabbitHost)) return;

                cfg.Host(rabbitHost, 5672, rabbitVHost ?? "/", h =>
                {
                    h.Username(rabbitUser ?? string.Empty);
                    h.Password(rabbitPass ?? string.Empty);

                });

                cfg.ReceiveEndpoint("loyalty.events", e =>
                {
                    e.ClearSerialization();
                    e.UseRawJsonSerializer(); 
                    e.ConfigureConsumer<PointsExpiringConsumer>(context);
                    e.ConfigureConsumer<TierUpgradedConsumer>(context);
                });

                cfg.UseRawJsonSerializer();

                cfg.Message<TicketPurchasedMessage>(m =>
                {
                    m.SetEntityName("TicketPurchased");
                });

                cfg.ConfigureEndpoints(context);
            });
        });

        return services;
    }

    private static IServiceCollection AddBackgroundJobs(this IServiceCollection services, IConfiguration configuration)
    {
        var dbConnectionString = configuration.GetConnectionString("DefaultConnection");

        services.AddHangfire(config => config
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(options => options.UseNpgsqlConnection(dbConnectionString)));

        services.AddHangfireServer(options => { options.WorkerCount = 2; });

        return services;
    }

    private static IServiceCollection AddExternalServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddGrpcClient<LoyaltyService.LoyaltyServiceClient>(o =>
        {
            var url = configuration["Grpc:LoyaltyServiceUrl"];
            if (!string.IsNullOrEmpty(url))
            {
                o.Address = new Uri(url);
            }
        });

        services.AddGrpcClient<AchievementsService.AchievementsServiceClient>(o =>
        {
            var url = configuration["Grpc:LoyaltyServiceUrl"];
            if (!string.IsNullOrEmpty(url))
            {
                o.Address = new Uri(url);
            }
        });

        services.AddOptions<LoyaltySettings>()
            .Bind(configuration.GetSection(LoyaltySettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        return services;
    }

    private static IServiceCollection AddDomainServices(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        services.Configure<PaymentProviderOptions>(configuration.GetSection(PaymentProviderOptions.SectionName));
        var paymentOptions = configuration.GetSection(PaymentProviderOptions.SectionName).Get<PaymentProviderOptions>()
                             ?? new PaymentProviderOptions();
        PaymentProviderGuard.EnsureAllowed(paymentOptions, environmentName);

        var checkoutPolicy = configuration.GetSection(CheckoutPolicyOptions.SectionName).Get<CheckoutPolicyOptions>()
                             ?? new CheckoutPolicyOptions();
        checkoutPolicy.ValidatedGraceMinutes();
        services.AddSingleton(checkoutPolicy);
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton<MockPaymentProvider>();
        services.AddSingleton<IPaymentProviderAdapter>(sp => sp.GetRequiredService<MockPaymentProvider>());
        services.AddSingleton<IRefundProvider>(sp => sp.GetRequiredService<MockPaymentProvider>());
        services.AddSingleton<ISeatTypeProvider, SeatTypeProvider>();
        services.AddTransient<PriceCalculator>();
        services.AddTransient<IPriceCalculator>(sp => sp.GetRequiredService<PriceCalculator>());
        services.AddTransient<IS4PriceCalculator>(sp => sp.GetRequiredService<PriceCalculator>());
        services.AddScoped<ICinemaAccessService, CinemaAccessService>();
        services.AddScoped<IStaffAuditService, StaffAuditService>();
        services.AddTransient<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddTransient<ITokenService, TokenService>();
        services.AddScoped<CustomerFactsWriter>();
        services.AddScoped<ICustomerFactsWriter>(provider => provider.GetRequiredService<CustomerFactsWriter>());
        services.AddScoped<CustomerRegistrationService>();
        services.AddTransient<IIdentityService, IdentityService>();
        services.AddTransient<IUserService, UserService>();
        services.AddScoped<ILoyaltyService, GrpcLoyaltyService>();
        services.AddScoped<IAdminLoyaltyService, GrpcLoyaltyService>();
        services.AddScoped<IAdminAchievementsService, GrpcAchievementsService>();
        
        return services;
    }
}
