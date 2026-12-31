using Cinema.Application.Common.Interfaces;
using NSubstitute;

namespace Cinema.OrdersTests;

// Keep existing failure-injection fixtures while exercising the provider boundary.
internal static class PaymentTestAdapter
{
    internal static IPaymentProviderAdapter AsProvider(this IPaymentService fixture)
    {
        var provider = Substitute.For<IPaymentProviderAdapter>();
        provider.CreatePaymentAsync(Arg.Any<CreatePaymentProviderRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<CreatePaymentProviderRequest>();
                var result = await fixture.ProcessPaymentAsync(request.Amount, request.Currency,
                    request.PaymentToken, call.Arg<CancellationToken>());
                var status = result.IsSuccess ? PaymentProviderStatus.Succeeded :
                    result.FailureCode == "payment_outcome_unknown" ? PaymentProviderStatus.Unknown : PaymentProviderStatus.Declined;
                return new PaymentProviderResult(status, result.TransactionId, request.Amount, request.Currency,
                    ErrorCode: result.FailureCode, ErrorMessage: result.ErrorMessage);
            });
        provider.CreateRefundAsync(Arg.Any<CreateRefundProviderRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<CreateRefundProviderRequest>();
                var result = await fixture.RefundPaymentAsync(request.ProviderPaymentId, call.Arg<CancellationToken>());
                return new RefundProviderResult(result.IsSuccess ? PaymentProviderStatus.Succeeded : PaymentProviderStatus.Unknown,
                    result.TransactionId, request.Amount, request.Currency);
            });
        provider.GetRefundStatusAsync(Arg.Any<GetRefundStatusRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RefundProviderResult(PaymentProviderStatus.Unknown));
        return provider;
    }
}
