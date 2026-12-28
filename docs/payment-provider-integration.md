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

## 6. Controlled Mock Simulator & Standalone Demo Redirect/3DS Page (S8 · T040)

In `Development`, `Test`, and `Demo` environments (strictly disabled with HTTP `404` in `Production`), `MockPaymentProvider` and `DemoPaymentsController` expose:

- **Simulator Control API** (`Admin`-only, non-Production):
  - `GET /demo/payments/control/list` (`demo:payments:list`) — inspect persisted payments, refunds, prepared scenarios, and outage state.
  - `POST /demo/payments/control/prepare` (`demo:payments:prepare`) — bind a deterministic behavior (`Success`, `Decline`, `Pending`, `DelayedSuccess`, `RequiresAction`, `TimeoutAfterSuccess`, `TimeoutAfterDecline`, `ProviderUnavailable`, `DuplicateWebhook`, `RefundPending`, `RefundTimeoutAfterSuccess`, `ManualReview`) and optional S8 decline reason code (`INSUFFICIENT_FUNDS`, `CARD_DECLINED`, `CARD_EXPIRED`, `LIMIT_EXCEEDED`, `AUTHENTICATION_FAILED`, `PAYMENT_CANCELLED`, `PAYMENT_REJECTED`) to an attempt/idempotency key.
  - `POST /demo/payments/control/resolve` (`demo:payments:resolve`) — settle `Pending`, `RequiresAction`, or `ManualReview` payments idempotently.
  - `POST /demo/payments/control/simulate-outage` / `POST /demo/payments/control/restore` — toggle simulated outage without mutating committed decisions.
  - `POST /demo/payments/control/replay-webhook` (`demo:payments:replay-webhook`) — build a signed webhook and deliver it through the verified D2 reconciliation boundary.
- **Standalone Demo Redirect & 3D Secure Pages** (non-Production only):
  - `GET /demo/payments/{paymentId}` — Demo redirect screen displaying order/attempt reference, amount, currency, synthetic payment method, permanent **"DEMO MODE — NO REAL CHARGE"** banner, and Approve / 3DS / Cancel actions.
  - `GET /demo/payments/{paymentId}/3ds` — Simulated 3D Secure screen with Approve / Decline (`AUTHENTICATION_FAILED`) / Cancel (`PAYMENT_CANCELLED`).
  - `POST /demo/payments/{paymentId}/decision` — Idempotent settlement + D2 webhook notification (never collects card numbers, CVV, bank passwords, or SMS codes, and never mimics a real bank).
- **Client Checkout Isolation (S8 #11)**: Checkout API payment tokens NEVER select decline/timeout/3DS outcomes; outcome control exists strictly outside the client checkout contract.
