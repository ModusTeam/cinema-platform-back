using Cinema.Infrastructure.Grpc.Loyalty;
using Cinema.Infrastructure.Options;
using Cinema.Infrastructure.Services;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Cinema.OrdersTests;

public class GrpcGoldCheckoutTests
{
    [Fact]
    public void Debit_Resolution_Matches_Loyalty_Wire_Examples()
    {
        var request = new ResolveCheckoutDebitRequest
        {
            UserId = "u", OrderId = "o", Amount = 150, IdempotencyKey = "k", CloseIfAbsent = true
        };
        var response = new ResolveCheckoutDebitResponse
        {
            Status = CheckoutDebitResolutionStatus.Conflict, BalanceAfter = 125, ErrorMessage = "ERR"
        };
        AssertWire(request, ResolveCheckoutDebitRequest.Parser, "0A017512016F18960122016B2801");
        AssertWire(response, ResolveCheckoutDebitResponse.Parser, "0804107D1A03455252");
    }

    [Fact]
    public void Gold_Compensation_Matches_Loyalty_Wire_Examples()
    {
        var request = new CompensateGoldLossRequest
        {
            CompensationId = "c", UserId = "u", OrderId = "o", AdminId = "a", Points = 25, Reason = "loss"
        };
        var response = new CompensateGoldLossResponse
        {
            CompensationId = "c", UserId = "u", OrderId = "o", Points = 25, Balance = 150, Tier = "GOLD", Success = true
        };
        AssertWire(request, CompensateGoldLossRequest.Parser, "0A01631201751A016F220161281932046C6F7373");
        AssertWire(response, CompensateGoldLossResponse.Parser, "0A01631201751A016F20192896013204474F4C443801");
    }

    private static void AssertWire<T>(T message, MessageParser<T> parser, string hex) where T : IMessage<T>
    {
        byte[] bytes = Convert.FromHexString(hex);
        message.ToByteArray().Should().Equal(bytes);
        Assert.Equal(message, parser.ParseFrom(bytes));
    }

    [Fact]
    public void Gold_Messages_Match_The_Loyalty_Wire_Examples()
    {
        byte[] request = Convert.FromHexString("0A017512016F");
        byte[] response = Convert.FromHexString("12054552524F52");
        var decoded = UseGoldUpgradeRequest.Parser.ParseFrom(request);
        decoded.UserId.Should().Be("u");
        decoded.OrderId.Should().Be("o");
        decoded.ToByteArray().Should().Equal(request);
        var error = UseGoldUpgradeResponse.Parser.ParseFrom(response);
        error.Success.Should().BeFalse();
        error.ErrorMessage.Should().Be("ERROR");
        error.ToByteArray().Should().Equal(response);
    }

    [Theory]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unavailable)]
    public async Task Lost_Use_Response_Is_Reconciled_With_The_Same_Identity(StatusCode status)
    {
        Guid userId = Guid.NewGuid();
        Guid orderId = Guid.NewGuid();
        LoyaltyService.LoyaltyServiceClient client = Substitute.For<LoyaltyService.LoyaltyServiceClient>();
        List<UseGoldUpgradeRequest> requests = [];
        client.UseGoldUpgradeAsync(Arg.Any<UseGoldUpgradeRequest>(), Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Add(call.Arg<UseGoldUpgradeRequest>());
                Task<UseGoldUpgradeResponse> response = requests.Count == 1
                    ? Task.FromException<UseGoldUpgradeResponse>(new RpcException(new Status(status, "response lost")))
                    : Task.FromResult(new UseGoldUpgradeResponse { Success = true });
                return new AsyncUnaryCall<UseGoldUpgradeResponse>(response, Task.FromResult(new Metadata()),
                    () => Status.DefaultSuccess, () => new Metadata(), () => { });
            });
        GrpcLoyaltyService service = new(client, NullLogger<GrpcLoyaltyService>.Instance,
            Options.Create(new LoyaltySettings { ApiKey = "test-key" }));

        var result = await service.UseGoldUpgradeAsync(userId, orderId, TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue();
        requests.Should().HaveCount(2);
        requests.Should().OnlyContain(request => request.UserId == userId.ToString() && request.OrderId == orderId.ToString());
    }
}
