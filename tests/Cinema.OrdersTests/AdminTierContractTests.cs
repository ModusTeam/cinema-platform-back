using Cinema.Application.AdminLoyalty.Commands;
using Cinema.Application.AdminLoyalty.Queries;
using Cinema.Application.AdminLoyalty.Validators;
using Cinema.Application.Common.Exceptions;
using Cinema.Infrastructure.Grpc.Loyalty;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class AdminTierContractTests
{
    [Theory]
    [InlineData("gold", "GOLD")]
    [InlineData(" SILVER ", "SILVER")]
    [InlineData("BRONZE", "BRONZE")]
    [InlineData(" ", "")]
    [InlineData(null, "")]
    public async Task Normalizes_Filter_Before_Rpc(string? input, string expected)
    {
        var validator = new GetAdminUsersQueryValidator();
        validator.Validate(new GetAdminUsersQuery(10, 0, input, null)).IsValid.Should().BeTrue();
        var client = Substitute.For<LoyaltyService.LoyaltyServiceClient>();
        string? sent = null;
        client.GetAdminUsersAsync(Arg.Any<GetAdminUsersRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.Arg<GetAdminUsersRequest>().TierFilter;
                return new AsyncUnaryCall<GetAdminUsersResponse>(Task.FromResult(new GetAdminUsersResponse()),
                    Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
            });
        var service = new GrpcLoyaltyService(client, NullLogger<GrpcLoyaltyService>.Instance,
            Options.Create(new LoyaltySettings { ApiKey = "test-key" }));
        await service.GetUsersAsync(10, 0, input, null, TestContext.Current.CancellationToken);
        sent.Should().Be(expected);
    }

    [Theory]
    [InlineData("BASE")]
    [InlineData("3")]
    public void Rejects_Non_Contract_Tiers(string tier)
    {
        var validator = new GetAdminUsersQueryValidator();
        validator.Validate(new GetAdminUsersQuery(10, 0, tier, null)).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task ModifyPoints_Forwards_OperationId_And_Maps_AlreadyExists_To_Conflict()
    {
        var client = Substitute.For<LoyaltyService.LoyaltyServiceClient>();
        var userId = Guid.NewGuid();
        ModifyUserPointsRequest? capturedKeyed = null;
        ModifyUserPointsRequest? capturedLegacy = null;

        client.ModifyUserPointsAsync(Arg.Any<ModifyUserPointsRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.Arg<ModifyUserPointsRequest>();
                if (req.HasOperationId && req.OperationId == "conflict-key")
                {
                    return new AsyncUnaryCall<ModifyUserPointsResponse>(
                        Task.FromException<ModifyUserPointsResponse>(new RpcException(new Status(StatusCode.AlreadyExists, "Operation parameters conflict."))),
                        Task.FromResult(new Metadata()),
                        () => new Status(StatusCode.AlreadyExists, "Operation parameters conflict."),
                        () => new Metadata(),
                        () => { });
                }

                if (req.HasOperationId)
                    capturedKeyed = req;
                else
                    capturedLegacy = req;

                return new AsyncUnaryCall<ModifyUserPointsResponse>(
                    Task.FromResult(new ModifyUserPointsResponse { UserId = req.UserId, Tier = "BRONZE", Balance = 125, Success = true }),
                    Task.FromResult(new Metadata()),
                    () => Status.DefaultSuccess,
                    () => new Metadata(),
                    () => { });
            });

        var service = new GrpcLoyaltyService(client, NullLogger<GrpcLoyaltyService>.Instance,
            Options.Create(new LoyaltySettings { ApiKey = "test-key" }));

        var keyed = await service.ModifyPointsAsync(userId, "admin-1", 25, "Service recovery", TestContext.Current.CancellationToken, "op-123");
        keyed.Balance.Should().Be(125);
        capturedKeyed.Should().NotBeNull();
        capturedKeyed!.HasOperationId.Should().BeTrue();
        capturedKeyed.OperationId.Should().Be("op-123");

        await service.ModifyPointsAsync(userId, "admin-1", 25, "Legacy adjustment", TestContext.Current.CancellationToken);
        capturedLegacy.Should().NotBeNull();
        capturedLegacy!.HasOperationId.Should().BeFalse();

        Func<Task> conflict = () => service.ModifyPointsAsync(userId, "admin-1", 26, "Service recovery", TestContext.Current.CancellationToken, "conflict-key");
        await conflict.Should().ThrowAsync<IdempotencyConflictException>().WithMessage("*conflict*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    public void ModifyPoints_Validator_Rejects_Invalid_OperationId(string invalidKey)
    {
        var validator = new ModifyUserPointsCommandValidator();
        validator.Validate(new ModifyUserPointsCommand(Guid.NewGuid(), "admin-1", 25, "Valid reason", invalidKey))
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void ModifyPoints_Validator_Allows_Null_And_Valid_OperationId()
    {
        var validator = new ModifyUserPointsCommandValidator();
        validator.Validate(new ModifyUserPointsCommand(Guid.NewGuid(), "admin-1", 25, "Valid reason", null))
            .IsValid.Should().BeTrue();
        validator.Validate(new ModifyUserPointsCommand(Guid.NewGuid(), "admin-1", 25, "Valid reason", "key_123-abc"))
            .IsValid.Should().BeTrue();
        validator.Validate(new ModifyUserPointsCommand(Guid.NewGuid(), "", 25, "Valid reason", "key_123"))
            .IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.Applied, Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Applied, 420)]
    [InlineData(Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.ClosedWithoutDebit, Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.ClosedWithoutDebit, 0)]
    [InlineData(Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.Unresolved, Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Unresolved, 0)]
    [InlineData(Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus.Conflict, Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Conflict, 0)]
    public async Task ResolveCheckoutDebit_Maps_All_Statuses_And_Treats_Transport_Failure_As_Unresolved(
        Cinema.Infrastructure.Grpc.Loyalty.CheckoutDebitResolutionStatus wireStatus,
        Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus expectedStatus,
        int balanceAfter)
    {
        var client = Substitute.For<LoyaltyService.LoyaltyServiceClient>();
        ResolveCheckoutDebitRequest? captured = null;
        client.ResolveCheckoutDebitAsync(Arg.Any<ResolveCheckoutDebitRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<ResolveCheckoutDebitRequest>();
                return new AsyncUnaryCall<ResolveCheckoutDebitResponse>(
                    Task.FromResult(new ResolveCheckoutDebitResponse { Status = wireStatus, BalanceAfter = balanceAfter }),
                    Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
            });
        var service = new GrpcLoyaltyService(client, NullLogger<GrpcLoyaltyService>.Instance,
            Options.Create(new LoyaltySettings { ApiKey = "test-key" }));
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        var resolved = await service.ResolveCheckoutDebitAsync(userId, orderId, 80, "key-1", true, TestContext.Current.CancellationToken);
        resolved.Status.Should().Be(expectedStatus);
        resolved.BalanceAfter.Should().Be(balanceAfter);
        captured!.CloseIfAbsent.Should().BeTrue();
        captured.Amount.Should().Be(80);

        client.ResolveCheckoutDebitAsync(Arg.Any<ResolveCheckoutDebitRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new AsyncUnaryCall<ResolveCheckoutDebitResponse>(
                Task.FromException<ResolveCheckoutDebitResponse>(new RpcException(new Status(StatusCode.Unavailable, "down"))),
                Task.FromResult(new Metadata()), () => new Status(StatusCode.Unavailable, "down"), () => new Metadata(), () => { }));
        var unavailable = await service.ResolveCheckoutDebitAsync(userId, orderId, 80, "key-1", true, TestContext.Current.CancellationToken);
        unavailable.Status.Should().Be(Cinema.Application.Common.Interfaces.CheckoutDebitResolutionStatus.Unresolved);
    }
}
