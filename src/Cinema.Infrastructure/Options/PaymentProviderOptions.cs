namespace Cinema.Infrastructure.Options;

public sealed class PaymentProviderOptions
{
    public const string SectionName = "Payments";

    public string Provider { get; set; } = "Mock";
    public string? MockStatePath { get; set; }
    public string WebhookSecret { get; set; } = "local-mock-webhook-secret";
    public bool AllowMockInProduction { get; set; } = false;
}

public static class PaymentProviderGuard
{
    public static void EnsureAllowed(PaymentProviderOptions options, string? environmentName)
    {
        if (!string.Equals(options.Provider, "Mock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("No adapter is registered for the configured payment provider.");

        if (string.IsNullOrWhiteSpace(environmentName) ||
            (string.Equals(environmentName.Trim(), "Production", StringComparison.OrdinalIgnoreCase) &&
             !options.AllowMockInProduction))
        {
            throw new InvalidOperationException(
                "MockPaymentProvider cannot be enabled in Production. Configure a verified external payment provider adapter (T031).");
        }
    }
}
