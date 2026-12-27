# Payment Provider Integration Guide (D2 · T012 / T031)

This guide describes how to implement, register, configure, and verify an external payment provider adapter inside CinemaPlatform's internal Payments boundary without modifying Orders or CinemaLoyalty business rules.

## 1. Boundary Rules (D2)

1. Payments remains an internal module of CinemaPlatform.
2. The provider adapter is registered via DI and configuration (`Payments` section).
3. Swapping the adapter must not alter Orders or CinemaLoyalty business logic.
4. The provider and its adapter never access Orders, Tickets, or CinemaLoyalty tables directly.
5. In `Production`, `MockPaymentProvider` blocks payment startup (`PaymentProviderGuard.EnsureAllowed`).

## 2. Five-Operation Contract (`IPaymentProviderAdapter`)

All provider responses are normalized to `PaymentProviderStatus`:
`Pending`, `RequiresAction`, `Unknown`, `Succeeded`, `Declined`, `Conflict`.

| Operation | Purpose | Key Rules |
|---|---|---|
| `CreatePaymentAsync` | Start a charge for fixed decimal `Amount`, 3-letter ISO `Currency`, and `IdempotencyKey`. | Reject `Amount <= 0` without calling provider. Same key + same params replays original result; same key + different amount/currency returns `Conflict`. |
| `GetPaymentStatusAsync` | Query authoritative payment status by `IdempotencyKey` / `ProviderPaymentId`. | Must never initiate a new charge. Required to recover after lost `CreatePaymentAsync` responses. |
| `CreateRefundAsync` | Start a full refund referencing confirmed `ProviderPaymentId` with a separate `RefundIdempotencyKey`. | Same key + same params replays original refund; mismatched amount/currency/payment returns `Conflict`. |
| `GetRefundStatusAsync` | Query authoritative refund status without issuing a second refund. | Required to recover after lost `CreateRefundAsync` responses. |
| `VerifyAndParseWebhookAsync` | Verify cryptographic signature before parsing or mutating state. | Reject invalid/missing signatures (`IsValid = false`). Duplicate deliveries with the same `EventId` must be idempotent. |

## 3. Configuration & DI Registration

```json
{
  "Payments": {
    "Provider": "YourProviderName",
    "WebhookSecret": "<configured-via-secret-store>",
    "MockStatePath": null
  }
}
```

Register your adapter in `ConfigureInfrastructureServices.AddDomainServices`:

```csharp
services.AddSingleton<IPaymentProviderAdapter, YourPaymentProviderAdapter>();
services.AddSingleton<IRefundProvider>(sp => (IRefundProvider)sp.GetRequiredService<IPaymentProviderAdapter>());
```

## 4. State Transitions & Idempotency

```text
CreatePayment
  ├── Succeeded       (final)
  ├── Declined        (final)
  ├── Pending         ──(webhook / GetPaymentStatus)──▶ Succeeded | Declined
  ├── RequiresAction  ──(3DS / redirect + webhook/lookup)──▶ Succeeded | Declined
  ├── Unknown         ──(GetPaymentStatus with same key)──▶ Succeeded | Declined | Pending | Unknown
  └── Conflict        (manual reconciliation; never retry with new key blindly)
```

- Client return from a redirect/3DS page never confirms payment on its own; always confirm via verified webhook or `GetPaymentStatusAsync`.
- Charge and refund operations always use distinct, deterministic idempotency keys.
- All monetary values use `decimal` with explicit uppercase 3-letter ISO currency (e.g., `UAH`). Never log payment tokens or webhook secrets.

## 5. Running the Shared Contract Tests (T031)

Subclass `PaymentAdapterContractTestsBase` in `tests/Cinema.OrdersTests/PaymentAdapterContractTests.cs` and run:

```powershell
dotnet test --project tests/Cinema.OrdersTests/Cinema.OrdersTests.csproj -c Release -- --filter-class '*PaymentAdapterContractTests'
```

Real-money payments remain disabled until sandbox verification (`PAY`) and explicit readiness sign-off (T031).
