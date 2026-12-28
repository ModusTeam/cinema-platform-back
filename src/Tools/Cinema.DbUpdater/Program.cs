using System.Globalization;
using System.Text.Json;
using Cinema.DbUpdater;
using Cinema.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

const string usage =
    "Usage: Cinema.DbUpdater [--check | --seed | --seed-demo [options] | --prepare-demo-scenarios [options] | --help | --restage-customer-fact <eventId>]";

if (args.Length == 1 && args[0] == "--help")
{
    Console.WriteLine(usage);
    Console.WriteLine("  (no flag)                  Apply pending migrations.");
    Console.WriteLine("  --check                    List migration status without changing the database.");
    Console.WriteLine("  --seed                     Apply migrations, then run configured seed operations.");
    Console.WriteLine("  --seed-demo [options]      Apply migrations, then run deterministic S1-S8 demo seed (forbidden in Production).");
    Console.WriteLine("    --seed-value <int>       Deterministic seed integer (default: 20260401).");
    Console.WriteLine("    --ref-time <iso-utc>     Reference UTC timestamp (default: 2026-06-15T12:00:00Z).");
    Console.WriteLine("    --mock-state <path>      MockPaymentProvider JSON state file path.");
    Console.WriteLine("    --registry-out <path>    Output path for DEMO-01..20 registry JSON (zero secrets).");
    Console.WriteLine("    --facts-out <path>       Output path for Loyalty business-facts replay JSON.");
    Console.WriteLine("  --prepare-demo-scenarios   Refresh expired temporary demo scenarios without touching history.");
    Console.WriteLine("  --restage-customer-fact <eventId>  Stage retained source history only; no migrations or seeds.");
    Console.WriteLine("Exit codes: 0 = success, 1 = pending migrations in check mode, 2 = error.");
    return 0;
}

Guid restageEventId = default;
bool restageRequested = args.Length == 2 && args[0] == "--restage-customer-fact"
    && Guid.TryParse(args[1], out restageEventId);
bool checkOnly = args.Length == 1 && args[0] == "--check";
bool seedRequested = args.Length == 1 && args[0] == "--seed";
bool seedDemoRequested = args.Length >= 1 && args[0] == "--seed-demo";
bool prepareScenariosRequested = args.Length >= 1 && args[0] == "--prepare-demo-scenarios";

if (!restageRequested && !checkOnly && !seedRequested && !seedDemoRequested && !prepareScenariosRequested && args.Length > 0)
{
    Console.Error.WriteLine("Invalid arguments.");
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
    builder.AddSimpleConsole(options => options.SingleLine = true));
ILogger logger = loggerFactory.CreateLogger("Cinema.DbUpdater");

string environment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
    ?? "Production";
logger.LogInformation("Environment: {Environment}", environment);

IConfiguration configuration;
try
{
    var configurationBuilder = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddJsonFile($"appsettings.{environment}.json", optional: true);

    if (environment == "Development")
    {
        configurationBuilder.AddUserSecrets<Program>(optional: true);
    }

    configuration = configurationBuilder.AddEnvironmentVariables().Build();
}
catch (Exception exception)
{
    logger.LogError("Configuration could not be loaded ({ExceptionType}). Check the updater's appsettings files.",
        exception.GetType().Name);
    return 2;
}

string? connectionString = configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    logger.LogError("Missing ConnectionStrings:DefaultConnection. Set ConnectionStrings__DefaultConnection or an updater user secret.");
    return 2;
}

try
{
    var connection = new NpgsqlConnectionStringBuilder(connectionString);
    if (string.IsNullOrWhiteSpace(connection.Host) || string.IsNullOrWhiteSpace(connection.Database))
    {
        logger.LogError("ConnectionStrings:DefaultConnection must specify Host and Database.");
        return 2;
    }
}
catch (Exception)
{
    logger.LogError("ConnectionStrings:DefaultConnection is invalid. Check its PostgreSQL connection string format.");
    return 2;
}

string? ReadOpt(string flag)
{
    for (int i = 1; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    }
    return null;
}

DemoSeedOptions BuildDemoOptions()
{
    int seedVal = int.TryParse(ReadOpt("--seed-value") ?? configuration["DemoSeed:Seed"], out var s) ? s : 20260401;
    string refRaw = ReadOpt("--ref-time") ?? configuration["DemoSeed:ReferenceUtc"] ?? "2026-06-15T12:00:00Z";
    if (!DateTime.TryParse(refRaw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var refUtc))
        throw new ArgumentException($"Invalid --ref-time value: {refRaw}");

    string defaultDir = Path.Combine(Path.GetTempPath(), "cinema-demo-seed");
    string mockState = ReadOpt("--mock-state") ?? configuration["Payments:MockStatePath"] ?? Path.Combine(defaultDir, "mock-payments-state.json");
    string registryOut = ReadOpt("--registry-out") ?? Path.Combine(defaultDir, "demo-registry.json");
    string factsOut = ReadOpt("--facts-out") ?? Path.Combine(defaultDir, "demo-loyalty-facts.json");

    // S6 #22: passwords come from env/config, separated by role tier, never logged or printed in reports.
    string Password(string key)
    {
        if (!seedDemoRequested) return string.Empty;
        string? value = configuration[key];
        return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"Missing {key} for demo seeding.");
    }

    string adminPwd = Password("DEMO_ADMIN_PASSWORD");
    string staffPwd = Password("DEMO_STAFF_PASSWORD");
    string customerPwd = Password("DEMO_CUSTOMER_PASSWORD");
    if (seedDemoRequested && (adminPwd == staffPwd || adminPwd == customerPwd || staffPwd == customerPwd))
        throw new InvalidOperationException("Demo passwords must be distinct for admin, staff and customers.");

    return new DemoSeedOptions(seedVal, refUtc, environment, mockState, registryOut, factsOut, adminPwd, staffPwd, customerPwd);
}

string operation = "Database configuration";
try
{
    if (restageRequested)
    {
        operation = "Customer fact restaging";
        return await CustomerFactReplayOperations.RunAsync(connectionString, configuration, restageEventId, logger, cancellation.Token);
    }

    if ((seedDemoRequested || prepareScenariosRequested) &&
        string.Equals(environment, "Production", StringComparison.OrdinalIgnoreCase))
    {
        logger.LogError("Demo seeding and temporary demo scenario preparation are strictly forbidden in Production (S6 #23).");
        return 2;
    }

    DemoSeedOptions? demo = seedDemoRequested || prepareScenariosRequested ? BuildDemoOptions() : null;
    await using var dataSource = DatabaseContextConfiguration.CreateDataSource(connectionString);
    var options = new DbContextOptionsBuilder<ApplicationDbContext>();
    DatabaseContextConfiguration.Configure(options, dataSource);
    await using var context = new ApplicationDbContext(options.Options);

    operation = "Database connection";
    logger.LogInformation("Connecting to PostgreSQL...");
    await context.Database.OpenConnectionAsync(cancellation.Token);

    operation = "Migration check";
    string[] applied = (await context.Database.GetAppliedMigrationsAsync(cancellation.Token)).ToArray();
    string[] pending = (await context.Database.GetPendingMigrationsAsync(cancellation.Token)).ToArray();
    logger.LogInformation("Applied migrations: {Count}", applied.Length);
    logger.LogInformation("Pending migrations: {Count}", pending.Length);

    foreach (string migration in pending)
    {
        logger.LogInformation("Pending: {Migration}", migration);
    }

    if (checkOnly)
    {
        logger.LogInformation(pending.Length == 0 ? "Database is up to date." : "Database has pending migrations.");
        return pending.Length == 0 ? 0 : 1;
    }

    if (pending.Length > 0)
    {
        if (prepareScenariosRequested)
            throw new InvalidOperationException("Apply migrations before preparing temporary scenarios.");
        operation = "Migration application";
        logger.LogInformation("Applying migrations...");
        await context.Database.MigrateAsync(cancellation.Token);
        logger.LogInformation("Migrations applied successfully.");
    }
    else
    {
        logger.LogInformation("Database is up to date.");
    }

    if (seedRequested)
    {
        operation = "Seeding";
        await SeedOperations.RunAsync(context, cancellation.Token);
        logger.LogInformation("No seed operations are configured; no seed data was changed.");
    }

    if (seedDemoRequested)
    {
        operation = "Deterministic Demo Seeding (S1-S8)";
        var demoOpts = demo ?? throw new InvalidOperationException("Demo options are required.");
        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(cancellation.Token);
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({demoOpts.Seed}::bigint)", cancellation.Token);
            await new DemoDataGenerator(context, logger).RunAsync(demoOpts, cancellation.Token);
            await transaction.CommitAsync(cancellation.Token);
        });
    }

    if (prepareScenariosRequested)
    {
        operation = "Temporary Demo Scenario Preparation (S7 #20)";
        var demoOpts = demo ?? throw new InvalidOperationException("Demo options are required.");
        var summary = await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(cancellation.Token);
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({demoOpts.Seed}::bigint)", cancellation.Token);
            var result = await new DemoDataGenerator(context, logger).PrepareTemporaryScenariosAsync(demoOpts, cancellation.Token);
            await transaction.CommitAsync(cancellation.Token);
            return result;
        });
        var output = JsonSerializer.SerializeToElement(summary);
        if (File.Exists(demoOpts.RegistryOutPath))
        {
            var registry = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(demoOpts.RegistryOutPath, cancellation.Token));
            var scenario = registry?["demoScenarios"]?["DEMO-07"];
            if (registry?["seed"]?.GetValue<int>() == demoOpts.Seed && scenario is not null &&
                scenario["sessionId"]?.GetValue<Guid>() == output.GetProperty("sessionId").GetGuid())
            {
                scenario["orderId"] = output.GetProperty("demo07OrderId").GetGuid();
                var path = demoOpts.RegistryOutPath;
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(temp, registry.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellation.Token);
                File.Move(temp, path, overwrite: true);
            }
        }
        Console.WriteLine(output.GetRawText());
    }

    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    logger.LogError("{Operation} cancelled.", operation);
    return 2;
}
catch (Exception exception)
{
    logger.LogError("{Operation} failed ({ExceptionType}: {Message}). Check PostgreSQL availability, credentials, and database state.",
        operation, exception.GetType().Name, exception.Message);
    return 2;
}
