using System.Security.Claims;
using Cinema.Api.Controllers.Admin;
using Cinema.Application.AdminLoyalty.Commands;
using Cinema.Application.Common.Exceptions;
using Cinema.Application.Common.Interfaces;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Cinema.BookingTests;

public class AdminLoyaltyRequestTests
{
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _orderId = Guid.NewGuid();

    private AdminLoyaltyController Controller(string? subject)
    {
        var context = new DefaultHttpContext();
        if (subject != null)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "test"));
        return new AdminLoyaltyController(_sender) { ControllerContext = new() { HttpContext = context } };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Invalid_actor_cannot_trigger_a_write(string? subject)
    {
        var controller = Controller(subject);
        Assert.IsType<UnauthorizedResult>(await controller.ModifyPoints(new(_userId, 25, "repair"), "key"));
        Assert.IsType<UnauthorizedResult>(await controller.CompensateGoldLoss(new(_userId, _orderId, 25, "loss"), "key"));
        Assert.IsType<UnauthorizedResult>(await controller.GrantVipStatus(_userId, new("award")));
        Assert.Empty(_sender.ReceivedCalls());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("other", "key")]
    public async Task Rejects_missing_or_conflicting_compensation_identity(string? body, string? header)
    {
        var result = await Controller(Guid.NewGuid().ToString())
            .CompensateGoldLoss(new(_userId, _orderId, 25, "loss", body), header);
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(_sender.ReceivedCalls());
    }

    [Fact]
    public async Task Sends_actor_target_and_operation_key_to_the_correct_command()
    {
        var actor = Guid.NewGuid().ToString();
        var controller = Controller(actor);
        var points = new AdminModifyPointsDto(_userId, "BRONZE", 125, true);
        var gold = new AdminGoldCompensationDto("key2", _userId, _orderId, 25, 150, "GOLD", true);
        _sender.Send(new ModifyUserPointsCommand(_userId, actor, 25, "repair", "key1")).Returns(points);
        _sender.Send(new CompensateGoldLossCommand("key2", _userId, _orderId, actor, 25, "loss")).Returns(gold);
        Assert.Equal(points, Assert.IsType<OkObjectResult>(
            await controller.ModifyPoints(new(_userId, 25, "repair"), "key1")).Value);
        Assert.Equal(gold, Assert.IsType<OkObjectResult>(
            await controller.CompensateGoldLoss(new(_userId, _orderId, 25, "loss"), "key2")).Value);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    public async Task Preserves_error_status_for_both_operations(int status)
    {
        var controller = Controller(Guid.NewGuid().ToString());
        Exception failure = status switch
        {
            404 => new KeyNotFoundException(),
            409 => new IdempotencyConflictException("conflicting replay"),
            _ => new ArgumentException()
        };
        _sender.Send(Arg.Any<ModifyUserPointsCommand>()).ThrowsAsync(failure);
        _sender.Send(Arg.Any<CompensateGoldLossCommand>()).ThrowsAsync(failure);
        var points = await controller.ModifyPoints(new(_userId, 25, "repair"), "key1");
        var gold = await controller.CompensateGoldLoss(new(_userId, _orderId, 25, "loss"), "key2");
        foreach (var response in new[] { points, gold })
        {
            var result = Assert.IsAssignableFrom<ObjectResult>(response);
            Assert.Equal(status, result.StatusCode);
            if (status == 409)
                Assert.Contains("code", Assert.IsType<ProblemDetails>(result.Value).Extensions.Keys);
        }
    }
}
