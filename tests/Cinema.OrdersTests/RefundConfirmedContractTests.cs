using System.Text.Json;
using Cinema.Application.Common.Contracts;
using FluentAssertions;
using Xunit;

namespace Cinema.OrdersTests;

public class RefundConfirmedContractTests
{
    [Fact]
    public void RefundConfirmedV1_Serializes_Required_D3_Fields_For_Paid_And_ZeroCash()
    {
        var id = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var confirmedAt = new DateTime(2026, 12, 27, 21, 0, 0, DateTimeKind.Utc);

        var paidEnvelope = new NestJsRefundConfirmedEvent(
            "RefundConfirmed",
            new RefundConfirmedV1(1, id, id, orderId, orderId, userId, sessionId, 250.50m, "UAH", confirmedAt));

        using var paidDoc = JsonDocument.Parse(JsonSerializer.Serialize(paidEnvelope));
        paidDoc.RootElement.GetProperty("pattern").GetString().Should().Be("RefundConfirmed");
        var data = paidDoc.RootElement.GetProperty("data");
        data.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        data.GetProperty("eventId").GetGuid().Should().Be(id);
        data.GetProperty("refundOperationId").GetGuid().Should().Be(id);
        data.GetProperty("orderId").GetGuid().Should().Be(orderId);
        data.GetProperty("purchaseId").GetGuid().Should().Be(orderId);
        data.GetProperty("userId").GetGuid().Should().Be(userId);
        data.GetProperty("sessionId").GetGuid().Should().Be(sessionId);
        data.GetProperty("paidAmount").GetDecimal().Should().Be(250.50m);
        data.GetProperty("currency").GetString().Should().Be("UAH");

        var zeroCashEnvelope = new NestJsRefundConfirmedEvent(
            "RefundConfirmed",
            new RefundConfirmedV1(1, id, id, orderId, orderId, userId, sessionId, 0m, null, confirmedAt));

        using var zeroDoc = JsonDocument.Parse(JsonSerializer.Serialize(zeroCashEnvelope));
        zeroDoc.RootElement.GetProperty("data").GetProperty("paidAmount").GetDecimal().Should().Be(0m);
        zeroDoc.RootElement.GetProperty("data").GetProperty("currency").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
