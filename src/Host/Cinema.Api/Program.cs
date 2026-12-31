using Cinema.Api.Middleware;
using Cinema.Api.Modules;
using Cinema.Application.Jobs;
using Hangfire;
using Cinema.Infrastructure.Services;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) =>
    configuration.ReadFrom.Configuration(context.Configuration));

builder.Services.AddWebServices(builder.Configuration, builder.Environment.EnvironmentName);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await app.InitialiseDatabaseAsync();
}

await app.SeedIdentityIfEnabledAsync();

app.Services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<CancelExpiredOrdersJob>(
    "cancel-expired-orders", job => job.Process(CancellationToken.None), Cron.Minutely());

app.Services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<SessionCompletionJob>(
    "complete-sessions", job => job.Process(CancellationToken.None), Cron.Minutely());

app.UseExceptionHandler();
app.UseSerilogRequestLogging();
app.UseMiddleware<RequestLogContextMiddleware>();
app.UseSwagger();
app.UseSwaggerUI();

if (app.Environment.IsProduction() == false)
{
    app.UseHttpsRedirection();
}
app.UseCors("AllowClient");
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();
app.MapHub<Cinema.Api.Hubs.TicketHub>("/tickets"); 
app.UseOutputCache();
app.UseHangfireDashboard();

app.MapInfrastructureEndpoints();
app.MapControllers();

app.Run();
