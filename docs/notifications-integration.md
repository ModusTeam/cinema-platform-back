# Notifications Module & Future CinemaNotifications Integration (D7 / S14)

## 1. Current Architecture (Isolated Module in CinemaPlatform)

- **Producers (CinemaLoyalty & CinemaPlatform)** emit immutable domain facts via transactional outbox only — producers never render channel templates or call SMTP directly.
  - `CinemaLoyalty` stages `loyalty.points_expiring` into `outbox_events` atomically with `last_expiry_notification_at` under a profile lock, using a deterministic `notificationId` derived from `(userId, expiresAtIso, window)`.
  - `OutboxPublisherService` delivers outbox rows to RabbitMQ with lease fencing, exponential backoff, and bounded retries.
- **Notifications Module in CinemaPlatform**:
  - `PointsExpiringConsumer` deduplicates `(notificationId, channel)` into `notification_deliveries` **before** ACKing RabbitMQ.
  - `NotificationDeliveryWorker` + `NotificationDeliveryService` process deliveries asynchronously outside checkout/booking paths so SMTP outages never block checkout.
  - Claims use `OwnerVersion` + `LeaseToken` fencing. Failed deliveries retry with exponential backoff (`5s * 2^(attempt-1)`, capped at `300s`), transitioning to `Quarantined` once `MaxAttempts` is exhausted.
  - Before sending, `NotificationDeliveryService` validates relevance (expiry deadline still in the future, current available loyalty balance `> 0`, recipient email present); stale deliveries transition to `SkippedStale`.
  - Operators can trigger `ManualReplayAsync(deliveryId)` on quarantined rows; replay re-runs the same relevance check.

## 2. Delivery Guarantee & Duplicate Window

- **Logical intent deduplication**: Guaranteed at-most-once logical record per `(notificationId, channel)` across duplicate RabbitMQ deliveries, retries, and service restarts.
- **Provider ACK boundary**: Standard SMTP does not support idempotency keys or lookup APIs. If the worker crashes *after* the SMTP server accepts the email but *before* `Delivered` commits locally, lease expiry will trigger a retry and may produce a rare duplicate transactional email. When migrating to an HTTP mail provider that supports idempotency keys or message lookup, pass `notificationId` as the provider idempotency key and lookup before retrying.

## 3. Scope Boundaries

- **SignalR seat availability / live booking updates remain in CinemaPlatform** (real-time booking coordination, not user notifications).
- **No external mail delivery** in Development, Test, or Demo — route SMTP strictly to local Mailpit.

## 4. Planned Future Categories (S14 — 12 Categories)

1. `loyalty.points_expiring` (active)
2. `loyalty.tier_upgraded` (active)
3. `loyalty.tier_downgraded`
4. `loyalty.birthday_reward_granted`
5. `loyalty.achievement_unlocked`
6. `orders.tickets_issued`
7. `orders.payment_requires_action`
8. `orders.refund_confirmed`
9. `orders.technical_refund_completed`
10. `sessions.cancelled_incident`
11. `sessions.rescheduled`
12. `marketing.campaigns_and_premieres` (requires explicit opt-in consent & one-click unsubscribe)

## 5. Planned Channels & Preferences

- **Channels**: Email, Telegram Bot, Web/Mobile Push, and Cabinet Notification Center (with read/unread state).
- **Localization & Templates**: Channel-specific localized templates owned exclusively by Notifications, keyed by `(type, locale, templateVersion)`.
- **Transactional vs Marketing**: Service/transactional notifications bypass marketing opt-out; marketing notifications strictly require explicit user consent and honor immediate unsubscribe.

## 6. Standalone `CinemaNotifications` Extraction & Single-Owner Handover

When extracting `CinemaNotifications` into a dedicated service with its own PostgreSQL database (zero cross-DB reads):
1. Freeze / stop `NotificationDeliveryWorker` and `PointsExpiringConsumer` in CinemaPlatform.
2. Migrate pending/quarantined rows and `(notificationId, channel)` deduplication history into `CinemaNotifications`'s own database.
3. Verify row counts and uniqueness constraints.
4. Enable `CinemaNotifications` consumers and workers as the **single active delivery owner**.
5. Never run both CinemaPlatform and `CinemaNotifications` delivery workers concurrently against the same queue.
