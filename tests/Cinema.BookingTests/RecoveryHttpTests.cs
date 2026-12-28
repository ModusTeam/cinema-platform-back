using System.Net;
using Xunit;
using System.Security.Claims;
using Cinema.Api.Controllers;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Common.Notifications;
using Cinema.Domain.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Cinema.BookingTests;

public class RecoveryHttpTests
{
    [Fact]
    public async Task Recovery_Routes_Validate_Identity_Role_And_Provider_Signature()
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        var checkout = Substitute.For<IOrderCheckoutOrchestrator>();
        var notifications = Substitute.For<INotificationDeliveryService>();
        var payments = Substitute.For<IPaymentProviderAdapter>();
        var ct = TestContext.Current.CancellationToken;
        checkout.CancelUncertainDebitAsync(user, id, Arg.Any<CancellationToken>()).Returns(Result.Success(id));
        notifications.ManualReplayAsync(id, Arg.Any<CancellationToken>()).Returns(true);
        payments.VerifyAndParseWebhookAsync(Arg.Any<PaymentWebhookPayload>(), Arg.Any<CancellationToken>())
            .Returns(new WebhookVerificationResult(false), new WebhookVerificationResult(true,
                new NormalizedPaymentWebhookEvent("evt", PaymentWebhookOperationType.Payment, "key", "ref",
                    PaymentProviderStatus.Succeeded, 10, "UAH", DateTime.UtcNow)));
        using var server = new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(checkout);
                services.AddSingleton(notifications);
                services.AddSingleton(payments);
                services.AddAuthentication("test").AddCookie("test", options =>
                {
                    options.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
                    options.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
                });
                services.AddControllers().AddApplicationPart(typeof(OrdersController).Assembly);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.Use(async (ctx, next) =>
                {
                    if (ctx.Request.Headers.TryGetValue("TestRole", out var role))
                        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                            new Claim(ClaimTypes.NameIdentifier, user.ToString()), new Claim(ClaimTypes.Role, role.ToString()) }, "test"));
                    await next();
                });
                app.UseAuthorization();
                app.UseEndpoints(e => e.MapControllers());
            }));
        using var client = server.CreateClient();
        string cancel = $"/api/orders/{id}/cancel-uncertain-debit";
        string replay = $"/api/admin/notifications/{id}/replay";
        const string hook = "/api/payments/webhook";
        (await client.PostAsync(cancel, null, ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.PostAsync(hook, new StringContent("{}"), ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        checkout.ReceivedCalls().Should().BeEmpty();
        (await client.PostAsync(hook, new StringContent("{}"), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        checkout.ReceivedCalls().Should().ContainSingle();
        client.DefaultRequestHeaders.Add("TestRole", "User");
        (await client.PostAsync(cancel, null, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync(replay, null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        notifications.ReceivedCalls().Should().BeEmpty();
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("TestRole", "Admin");
        (await client.PostAsync(replay, null, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        await notifications.Received(1).ManualReplayAsync(id, Arg.Any<CancellationToken>());
    }
}
