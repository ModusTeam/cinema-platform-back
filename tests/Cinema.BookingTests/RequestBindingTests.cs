using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Cinema.Api.Controllers;
using Cinema.Application.Common.Interfaces;
using Cinema.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Cinema.BookingTests;

public class RequestBindingTests
{
    [Theory]
    [InlineData("POST", "/demo/payments/control/resolve", """{"paymentIdOrKey":"demo"}""", 400)]
    [InlineData("POST", "/demo/payments/control/resolve", """{"paymentIdOrKey":"demo","approved":false}""", 200)]
    [InlineData("POST", "/api/sessions/{id}/resume", "{}", 400)]
    [InlineData("POST", "/api/sessions/{id}/resume", """{"delayMinutes":0}""", 200)]
    [InlineData("PUT", "/api/sessions/{id}/sales-window", "{}", 400)]
    [InlineData("PUT", "/api/sessions/{id}/sales-window", """{"salesOpenAtUtc":"2026-12-24T10:00:00Z"}""", 200)]
    public async Task Explicit_values_are_distinct_from_omitted_fields(string method, string path, string body, int status)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<IOrderCheckoutOrchestrator>());
        builder.Services.AddSingleton<MockPaymentProvider>();
        builder.Services.AddControllers(options => options.Filters.Add(new EchoBoundRequest()))
            .AddApplicationPart(typeof(SessionsController).Assembly);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Admin")], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{id}", Guid.NewGuid().ToString()))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(request, ct);
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        if (response.IsSuccessStatusCode && path.Contains("resolve", StringComparison.Ordinal))
        {
            var bound = await response.Content.ReadFromJsonAsync<ResolveDemoPaymentRequest>(ct);
            Assert.NotNull(bound);
            Assert.False(bound.Approved);
            Assert.True(bound.TriggerWebhook);
        }
    }

    // Stop after MVC validation so no payment or session state is changed.
    private sealed class EchoBoundRequest : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext context) =>
            context.Result = new OkObjectResult(context.ActionArguments["request"]);
    }
}
