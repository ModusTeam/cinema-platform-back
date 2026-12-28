using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cinema.Application.Common.Interfaces;
using Cinema.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cinema.Infrastructure.Services;

public enum MockPaymentBehavior
{
    Success,
    Decline,
    Pending,
    DelayedSuccess,
    RequiresAction,
    TimeoutAfterSuccess,
    TimeoutAfterDecline,
    ProviderUnavailable,
    RefundPending,
    RefundTimeoutAfterSuccess
}

/// <summary>
/// Persistent mock payment provider for Development, Test, and Demo environments (D2 / T012).
/// Persists charges, refunds, and scripted fault behaviors across process restarts.
/// Never logs payment tokens or secrets.
/// </summary>
public sealed class MockPaymentProvider : IPaymentProviderAdapter, IRefundProvider
{
    public const string SignatureHeader = "X-Payment-Signature";

    private readonly string _statePath;
    private readonly string _webhookSecret;
    private readonly ILogger<MockPaymentProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public bool SupportsStableIdempotency => true;
    public bool SupportsAuthoritativeLookup => true;

    public MockPaymentProvider(
        IOptions<PaymentProviderOptions> options,
        ILogger<MockPaymentProvider> logger)
    {
        var value = options.Value;
        _webhookSecret = string.IsNullOrWhiteSpace(value.WebhookSecret)
            ? "local-mock-webhook-secret"
            : value.WebhookSecret;
        _statePath = string.IsNullOrWhiteSpace(value.MockStatePath)
            ? Path.Combine(Path.GetTempPath(), "cinema-mock-payments", "state.json")
            : value.MockStatePath;
        _logger = logger;
    }

    public async Task ConfigureBehaviorAsync(string idempotencyKey, MockPaymentBehavior behavior, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            state.Behaviors[idempotencyKey] = behavior;
            SaveStateUnsafe(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetOutageAsync(bool unavailable, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            state.GlobalOutage = unavailable;
            SaveStateUnsafe(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompleteActionAsync(string idempotencyKey, bool approved, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            if (state.Payments.TryGetValue(idempotencyKey, out var payment) &&
                payment.Status is PaymentProviderStatus.Pending or PaymentProviderStatus.RequiresAction)
            {
                payment.Status = approved ? PaymentProviderStatus.Succeeded : PaymentProviderStatus.Declined;
                payment.ActionUrl = null;
                payment.ErrorCode = approved ? null : "action_declined";
                payment.ErrorMessage = approved ? null : "Customer declined 3DS/action verification.";
                payment.OccurredAtUtc = DateTime.UtcNow;
                SaveStateUnsafe(state);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PaymentProviderResult> CreatePaymentAsync(CreatePaymentProviderRequest request, CancellationToken ct = default)
    {
        if (request.Amount <= 0m)
        {
            return new PaymentProviderResult(
                PaymentProviderStatus.Declined,
                ErrorCode: "zero_or_negative_amount",
                ErrorMessage: "Zero or negative payment amount does not invoke a monetary charge.");
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) ||
            string.IsNullOrWhiteSpace(request.Currency) ||
            request.Currency.Length != 3 ||
            !request.Currency.All(char.IsAsciiLetterUpper))
        {
            return new PaymentProviderResult(
                PaymentProviderStatus.Declined,
                ErrorCode: "invalid_request",
                ErrorMessage: "Idempotency key and 3-letter uppercase ISO currency are required.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            if (state.GlobalOutage)
            {
                return new PaymentProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider outage simulated.");
            }

            if (state.Payments.TryGetValue(request.IdempotencyKey, out var existing))
            {
                if (existing.Amount != request.Amount ||
                    !string.Equals(existing.Currency, request.Currency, StringComparison.Ordinal))
                {
                    return new PaymentProviderResult(
                        PaymentProviderStatus.Conflict,
                        existing.ProviderPaymentId,
                        existing.Amount,
                        existing.Currency,
                        ErrorCode: "idempotency_conflict",
                        ErrorMessage: "Idempotency key already bound to a different amount or currency.");
                }

                return ToPaymentResult(existing);
            }

            var behavior = ResolveBehavior(state, request.IdempotencyKey, request.PaymentToken);
            if (behavior == MockPaymentBehavior.ProviderUnavailable)
            {
                return new PaymentProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider unavailable.");
            }

            var providerId = $"mpay_{Guid.NewGuid():N}"[..21];
            var now = DateTime.UtcNow;
            var status = behavior switch
            {
                MockPaymentBehavior.Decline or MockPaymentBehavior.TimeoutAfterDecline => PaymentProviderStatus.Declined,
                MockPaymentBehavior.Pending or MockPaymentBehavior.DelayedSuccess => PaymentProviderStatus.Pending,
                MockPaymentBehavior.RequiresAction => PaymentProviderStatus.RequiresAction,
                _ => PaymentProviderStatus.Succeeded
            };

            var record = new StoredPayment
            {
                AttemptId = request.AttemptId,
                IdempotencyKey = request.IdempotencyKey,
                ProviderPaymentId = providerId,
                Amount = request.Amount,
                Currency = request.Currency,
                Status = status,
                Behavior = behavior,
                ActionUrl = status == PaymentProviderStatus.RequiresAction
                    ? $"/mock-payments/action/{providerId}"
                    : null,
                ErrorCode = status == PaymentProviderStatus.Declined ? "card_declined" : null,
                ErrorMessage = status == PaymentProviderStatus.Declined ? "Insufficient funds" : null,
                OccurredAtUtc = now
            };

            state.Payments[request.IdempotencyKey] = record;
            state.PaymentKeyByProviderId[providerId] = request.IdempotencyKey;
            SaveStateUnsafe(state);

            _logger.LogInformation(
                "MockPaymentProvider recorded payment attempt {AttemptId} ({Amount} {Currency}) -> {Status} [{ProviderId}]",
                request.AttemptId, request.Amount, request.Currency, status, providerId);

            if (behavior is MockPaymentBehavior.TimeoutAfterSuccess or MockPaymentBehavior.TimeoutAfterDecline)
            {
                throw new TimeoutException("Simulated timeout after provider committed payment decision.");
            }

            return ToPaymentResult(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PaymentProviderResult> GetPaymentStatusAsync(GetPaymentStatusRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            if (state.GlobalOutage)
            {
                return new PaymentProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider outage simulated.");
            }

            StoredPayment? record = null;
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
                state.Payments.TryGetValue(request.IdempotencyKey, out record);
            if (record is null && !string.IsNullOrWhiteSpace(request.ProviderPaymentId) &&
                state.PaymentKeyByProviderId.TryGetValue(request.ProviderPaymentId, out var key))
                state.Payments.TryGetValue(key, out record);

            if (record is null)
            {
                // Lookup NEVER charges; absence without authoritative decision is Unknown.
                return new PaymentProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "not_found",
                    ErrorMessage: "Payment record not found on provider.");
            }

            if (record.Amount != request.ExpectedAmount ||
                !string.Equals(record.Currency, request.ExpectedCurrency, StringComparison.Ordinal))
            {
                return new PaymentProviderResult(
                    PaymentProviderStatus.Conflict,
                    record.ProviderPaymentId,
                    record.Amount,
                    record.Currency,
                    ErrorCode: "amount_or_currency_mismatch",
                    ErrorMessage: "Provider payment amount or currency does not match expected values.");
            }

            if (record.Behavior == MockPaymentBehavior.DelayedSuccess &&
                record.Status == PaymentProviderStatus.Pending)
            {
                record.Status = PaymentProviderStatus.Succeeded;
                record.OccurredAtUtc = DateTime.UtcNow;
                SaveStateUnsafe(state);
            }

            return ToPaymentResult(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RefundProviderResult> CreateRefundAsync(CreateRefundProviderRequest request, CancellationToken ct = default)
    {
        if (request.Amount <= 0m)
        {
            return new RefundProviderResult(
                PaymentProviderStatus.Declined,
                ErrorCode: "zero_or_negative_amount",
                ErrorMessage: "Refund amount must be positive.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            if (state.GlobalOutage)
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider outage simulated.");
            }

            if (state.Refunds.TryGetValue(request.RefundIdempotencyKey, out var existing))
            {
                if (existing.Amount != request.Amount ||
                    !string.Equals(existing.Currency, request.Currency, StringComparison.Ordinal) ||
                    !string.Equals(existing.ProviderPaymentId, request.ProviderPaymentId, StringComparison.Ordinal))
                {
                    return new RefundProviderResult(
                        PaymentProviderStatus.Conflict,
                        existing.ProviderRefundId,
                        existing.Amount,
                        existing.Currency,
                        ErrorCode: "idempotency_conflict",
                        ErrorMessage: "Refund idempotency key already bound to different parameters.");
                }

                return ToRefundResult(existing);
            }

            if (!state.PaymentKeyByProviderId.TryGetValue(request.ProviderPaymentId, out var payKey) ||
                !state.Payments.TryGetValue(payKey, out var payment) ||
                payment.Status != PaymentProviderStatus.Succeeded)
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Declined,
                    ErrorCode: "charge_not_refundable",
                    ErrorMessage: "Confirmed payment not found for refund.");
            }

            // Full refunds only. A pending refund also reserves the entire charge.
            if (state.Refunds.Values.Any(r => r.ProviderPaymentId == request.ProviderPaymentId &&
                    r.Status != PaymentProviderStatus.Declined))
                return new RefundProviderResult(PaymentProviderStatus.Conflict, ErrorCode: "charge_already_refunded");

            if (payment.Amount != request.Amount ||
                !string.Equals(payment.Currency, request.Currency, StringComparison.Ordinal))
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Conflict,
                    ErrorCode: "refund_amount_mismatch",
                    ErrorMessage: "Refund amount or currency does not match confirmed payment.");
            }

            var behavior = state.Behaviors.TryGetValue(request.RefundIdempotencyKey, out var scripted)
                ? scripted
                : MockPaymentBehavior.Success;

            if (behavior == MockPaymentBehavior.ProviderUnavailable)
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider unavailable.");
            }

            var refundId = $"mref_{Guid.NewGuid():N}"[..21];
            var status = behavior switch
            {
                MockPaymentBehavior.Decline => PaymentProviderStatus.Declined,
                MockPaymentBehavior.RefundPending or MockPaymentBehavior.Pending => PaymentProviderStatus.Pending,
                _ => PaymentProviderStatus.Succeeded
            };

            var record = new StoredRefund
            {
                OperationId = request.OperationId,
                RefundIdempotencyKey = request.RefundIdempotencyKey,
                ProviderPaymentId = request.ProviderPaymentId,
                ProviderRefundId = refundId,
                Amount = request.Amount,
                Currency = request.Currency,
                Status = status,
                Behavior = behavior,
                ErrorCode = status == PaymentProviderStatus.Declined ? "refund_declined" : null,
                ErrorMessage = status == PaymentProviderStatus.Declined ? "Refund declined by mock provider." : null,
                OccurredAtUtc = DateTime.UtcNow
            };

            state.Refunds[request.RefundIdempotencyKey] = record;
            state.RefundKeyByProviderId[refundId] = request.RefundIdempotencyKey;
            SaveStateUnsafe(state);

            if (behavior == MockPaymentBehavior.RefundTimeoutAfterSuccess)
            {
                throw new TimeoutException("Simulated timeout after provider committed refund.");
            }

            return ToRefundResult(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RefundProviderResult> GetRefundStatusAsync(GetRefundStatusRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = LoadStateUnsafe();
            if (state.GlobalOutage)
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "provider_unavailable",
                    ErrorMessage: "Mock payment provider outage simulated.");
            }

            StoredRefund? record = null;
            if (!string.IsNullOrWhiteSpace(request.RefundIdempotencyKey))
                state.Refunds.TryGetValue(request.RefundIdempotencyKey, out record);
            if (record is null && !string.IsNullOrWhiteSpace(request.ProviderRefundId) &&
                state.RefundKeyByProviderId.TryGetValue(request.ProviderRefundId, out var key))
                state.Refunds.TryGetValue(key, out record);

            if (record is null)
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Unknown,
                    ErrorCode: "not_found",
                    ErrorMessage: "Refund record not found on provider.");
            }

            if (record.Amount != request.ExpectedAmount ||
                !string.Equals(record.Currency, request.ExpectedCurrency, StringComparison.Ordinal) ||
                !string.Equals(record.ProviderPaymentId, request.ProviderPaymentId, StringComparison.Ordinal))
            {
                return new RefundProviderResult(
                    PaymentProviderStatus.Conflict,
                    record.ProviderRefundId,
                    record.Amount,
                    record.Currency,
                    ErrorCode: "refund_mismatch",
                    ErrorMessage: "Provider refund parameters do not match expected values.");
            }

            if (record.Behavior == MockPaymentBehavior.RefundPending &&
                record.Status == PaymentProviderStatus.Pending)
            {
                record.Status = PaymentProviderStatus.Succeeded;
                record.OccurredAtUtc = DateTime.UtcNow;
                SaveStateUnsafe(state);
            }

            return ToRefundResult(record);
        }
        finally
        {
            _gate.Release();
        }
    }

    public string SignWebhook(string rawBody)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_webhookSecret));
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody)));
    }

    public Task<WebhookVerificationResult> VerifyAndParseWebhookAsync(PaymentWebhookPayload payload, CancellationToken ct = default)
    {
        string? signature = null;
        foreach (var kv in payload.Headers)
        {
            if (string.Equals(kv.Key, SignatureHeader, StringComparison.OrdinalIgnoreCase))
            {
                signature = kv.Value;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(signature))
        {
            return Task.FromResult(new WebhookVerificationResult(false, null, "Missing webhook signature header."));
        }

        var expected = SignWebhook(payload.RawBody);
        var actualBytes = Encoding.UTF8.GetBytes(signature.Trim());
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        if (actualBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return Task.FromResult(new WebhookVerificationResult(false, null, "Invalid webhook signature."));
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<NormalizedPaymentWebhookEvent>(payload.RawBody, JsonOptions);
            if (parsed is null ||
                string.IsNullOrWhiteSpace(parsed.EventId) ||
                string.IsNullOrWhiteSpace(parsed.IdempotencyKey) ||
                string.IsNullOrWhiteSpace(parsed.ProviderReference) ||
                parsed.Amount <= 0m ||
                string.IsNullOrWhiteSpace(parsed.Currency))
            {
                return Task.FromResult(new WebhookVerificationResult(false, null, "Malformed webhook payload."));
            }

            return Task.FromResult(new WebhookVerificationResult(true, parsed));
        }
        catch (JsonException)
        {
            return Task.FromResult(new WebhookVerificationResult(false, null, "Invalid webhook JSON payload."));
        }
    }

    async Task<RefundProviderOutcome> IRefundProvider.SubmitAsync(RefundProviderRequest request, CancellationToken ct)
    {
        var result = await CreateRefundAsync(
            new CreateRefundProviderRequest(request.OperationId, request.IdempotencyKey, request.ChargeReference, request.Amount, request.Currency), ct);
        return ToLegacyRefundOutcome(result);
    }

    async Task<RefundLookup> IRefundProvider.LookupAsync(RefundProviderRequest request, CancellationToken ct)
    {
        var result = await GetRefundStatusAsync(
            new GetRefundStatusRequest(request.OperationId, request.IdempotencyKey, null, request.ChargeReference, request.Amount, request.Currency), ct);
        if (result.Status == PaymentProviderStatus.Unknown && result.ErrorCode == "not_found")
            return new RefundLookup(true, null);
        return new RefundLookup(false, ToLegacyRefundOutcome(result));
    }

    private static RefundProviderOutcome ToLegacyRefundOutcome(RefundProviderResult result) =>
        new(result.Status switch
        {
            PaymentProviderStatus.Succeeded => RefundOutcomeKind.Succeeded,
            PaymentProviderStatus.Declined => RefundOutcomeKind.Declined,
            PaymentProviderStatus.Pending => RefundOutcomeKind.Pending,
            _ => RefundOutcomeKind.Unknown
        }, result.ProviderRefundId, result.ErrorCode, result.OccurredAtUtc);

    private static MockPaymentBehavior ResolveBehavior(MockState state, string idempotencyKey, string token)
    {
        if (state.Behaviors.TryGetValue(idempotencyKey, out var scripted))
            return scripted;
        return token switch
        {
            "test_fail_token" => MockPaymentBehavior.Decline,
            "test_requires_action_token" => MockPaymentBehavior.RequiresAction,
            "test_pending_token" => MockPaymentBehavior.DelayedSuccess,
            "test_timeout_after_success_token" => MockPaymentBehavior.TimeoutAfterSuccess,
            "test_timeout_after_decline_token" => MockPaymentBehavior.TimeoutAfterDecline,
            "test_unavailable_token" => MockPaymentBehavior.ProviderUnavailable,
            _ => MockPaymentBehavior.Success
        };
    }

    private static PaymentProviderResult ToPaymentResult(StoredPayment record) =>
        new(record.Status, record.ProviderPaymentId, record.Amount, record.Currency,
            record.ActionUrl, record.ErrorCode, record.ErrorMessage, record.OccurredAtUtc);

    private static RefundProviderResult ToRefundResult(StoredRefund record) =>
        new(record.Status, record.ProviderRefundId, record.Amount, record.Currency,
            record.ErrorCode, record.ErrorMessage, record.OccurredAtUtc);

    private MockState LoadStateUnsafe()
    {
        if (!File.Exists(_statePath)) return new MockState();
        var json = File.ReadAllText(_statePath);
        return JsonSerializer.Deserialize<MockState>(json, JsonOptions) ?? new MockState();
    }

    private void SaveStateUnsafe(MockState state)
    {
        var directory = Path.GetDirectoryName(_statePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        var tempPath = $"{_statePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(tempPath, _statePath, overwrite: true);
    }

    private sealed class MockState
    {
        public bool GlobalOutage { get; set; }
        public Dictionary<string, MockPaymentBehavior> Behaviors { get; set; } = new();
        public Dictionary<string, StoredPayment> Payments { get; set; } = new();
        public Dictionary<string, string> PaymentKeyByProviderId { get; set; } = new();
        public Dictionary<string, StoredRefund> Refunds { get; set; } = new();
        public Dictionary<string, string> RefundKeyByProviderId { get; set; } = new();
    }

    private sealed class StoredPayment
    {
        public Guid AttemptId { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public string ProviderPaymentId { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string Currency { get; set; } = "UAH";
        public PaymentProviderStatus Status { get; set; }
        public MockPaymentBehavior Behavior { get; set; }
        public string? ActionUrl { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTime OccurredAtUtc { get; set; }
    }

    private sealed class StoredRefund
    {
        public Guid OperationId { get; set; }
        public string RefundIdempotencyKey { get; set; } = string.Empty;
        public string ProviderPaymentId { get; set; } = string.Empty;
        public string ProviderRefundId { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string Currency { get; set; } = "UAH";
        public PaymentProviderStatus Status { get; set; }
        public MockPaymentBehavior Behavior { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTime OccurredAtUtc { get; set; }
    }
}
