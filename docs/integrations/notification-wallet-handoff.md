# WalletService to NotificationService Integration Handoff

WalletService sends outbound REST notifications to NotificationService for withdrawal updates, Stripe wallet top-ups, and auction deposit holds. Two items are required on the NotificationService side before end-to-end delivery works in all flows:

1. Configure `WalletNotificationAuth:ServiceKey` in NotificationService to match WalletService's `NOTIFICATION_SERVICE_KEY` (at least 32 UTF-8 bytes). Without this key, all WalletService notification calls return HTTP 401.
2. Implement `POST /api/v1/notifications/wallet-topups` and authorize it under the `WalletNotifications` authentication scheme. Every settled Stripe wallet top-up currently fails with HTTP 404 until this route exists.

The withdrawal contract (`POST /api/v1/notifications/withdrawal-events`) and auction deposit contract (`POST /api/v1/notifications/auction-deposits`) already match between both services.

## Architecture and Delivery Flow

WalletService never rolls back a committed financial transaction if NotificationService is unavailable. For withdrawals and Stripe wallet top-ups, WalletService records a queued audit entry in the same database transaction as the ledger change, commits, and dispatches the HTTP request immediately afterward. A background retry worker polls every 30 seconds and retries unconfirmed events with exponential backoff (1, 2, 4, 8, 16, 32, 60 minutes) up to 8 failed attempts before marking an event abandoned.

```mermaid
sequenceDiagram
    participant W as WalletService
    participant DB as Wallet DB
    participant N as NotificationService

    W->>DB: Commit ledger change + NotificationQueued audit row
    W->>N: POST /api/v1/notifications/{route} (X-Internal-Service-Key)
    alt HTTP 2xx
        N-->>W: 200 OK { sourceEventId, notificationId, isReplay }
        W->>DB: Record NotificationDelivered
    else HTTP 409 (Stripe top-up conflict)
        N-->>W: 409 Conflict
        W->>DB: Record NotificationDispatchFailed + NotificationAbandoned (ReconciliationRequired)
    else HTTP 5xx / timeout / network error
        N-->>W: Error or timeout (10s default)
        W->>DB: Record NotificationDispatchFailed (retried up to 8 times)
    end
```

## Authentication and Configuration

WalletService calls NotificationService directly over internal HTTP/JSON without an `Authorization` header and without `x-user-*` headers.

| Side | Configuration Key / Environment Variable | Requirement |
| :--- | :--- | :--- |
| WalletService (URL) | `NOTIFICATION_SERVICE_URL` or `Services:Notification:BaseUrl` | Defaults to `http://localhost:8007/` (or `http://notification-service:8007` in Docker Compose). |
| WalletService (Key) | `NOTIFICATION_SERVICE_KEY` or `Services:Notification:ServiceKey` | Sent in the `X-Internal-Service-Key` header. Placeholder strings are ignored. |
| WalletService (Timeout) | `NOTIFICATION_SERVICE_TIMEOUT_SECONDS` or `Services:Notification:TimeoutSeconds` | Defaults to 10 seconds (allowed range: 1 to 120). |
| NotificationService (Key) | `WalletNotificationAuth:ServiceKey` (`WalletNotificationAuth__ServiceKey` or Compose `WALLET_NOTIFICATION_SERVICE_KEY`) | Must be set to the exact same secret (minimum 32 UTF-8 bytes). Do not rely on `InternalSecurity:ServiceKey`, which `WalletNotificationAuth` does not read. |

## Required Action 1: Implement `POST /api/v1/notifications/wallet-topups`

WalletService dispatches this event once when a Stripe wallet top-up transitions to `Settled` (from either the Stripe webhook handler or the pending-topup reconciliation worker). It does not send events for pending, failed, expired, duplicate webhook replays, or direct payment orders.

### Authentication

Add `/api/v1/notifications/wallet-topups` to the path allowlist in `WalletNotificationAuth` alongside `/api/v1/notifications/withdrawal-events` and `/api/v1/notifications/auction-deposits`, protected by the `WalletNotificationWriter` policy (`X-Internal-Service-Key`).

### Request Payload

Content-Type: `application/json` (camelCase).

```json
{
  "sourceEventId": "wallet-topup:11111111-2222-3333-4444-555555555555:succeeded",
  "topupId": "11111111-2222-3333-4444-555555555555",
  "transactionId": "33333333-4444-5555-6666-777777777777",
  "recipientUserId": "44444444-5555-6666-7777-888888888888",
  "amount": 500000,
  "currency": "VND",
  "confirmedAt": "2026-11-29T08:00:00Z",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

| Field | Type | Constraints and Notes |
| :--- | :--- | :--- |
| `sourceEventId` | string (required) | Deterministic idempotency key in the format `wallet-topup:{topupId}:succeeded`. Max 255 characters, no control characters. |
| `topupId` | UUID (required) | Non-empty Wallet top-up identifier. |
| `transactionId` | UUID (required) | Non-empty ledger transaction identifier for the credited `TopupStripe` entry. |
| `recipientUserId` | UUID (required) | Non-empty wallet owner user ID. |
| `amount` | int64 (required) | Positive integer VND amount (`> 0`). |
| `currency` | string (required) | Always `"VND"`. |
| `confirmedAt` | DateTimeOffset (required) | UTC timestamp when WalletService committed the credit. Preserved unchanged across retries. |
| `traceId` | string (optional) | W3C trace identifier, max 100 characters, no control characters. May change on retry; exclude it from the idempotency payload hash. |

### Expected Response (HTTP 200)

```json
{
  "sourceEventId": "wallet-topup:11111111-2222-3333-4444-555555555555:succeeded",
  "notificationId": "22222222-3333-4444-5555-666666666666",
  "isReplay": false,
  "deliveries": []
}
```

WalletService extracts `notificationId` (or `id`) from the JSON root or from a `data` wrapper object. Any HTTP 2xx marks the event as `NotificationDelivered`.

### Idempotency and Error Semantics

| Status | Meaning | WalletService Behavior |
| :--- | :--- | :--- |
| 200 OK | Notification created (`isReplay: false`) or exact replay of the same `sourceEventId` and business fields (`isReplay: true`). | Marks event `NotificationDelivered` and stops retrying. |
| 400 Bad Request | Validation failure. | Logs `NotificationDispatchFailed` and retries up to 8 times. |
| 401 Unauthorized | Missing or invalid `X-Internal-Service-Key`. | Logs `NotificationDispatchFailed` and retries up to 8 times. |
| 409 Conflict | Same `sourceEventId` was previously accepted with different business fields (recipient, amount, topupId, transactionId, currency, or confirmedAt). | Logs an error, marks event `NotificationAbandoned` with `ReconciliationRequired = true`, and stops retrying without changing `sourceEventId`. |
| 5xx / Timeout | Transient downstream failure. | Logs `NotificationDispatchFailed` and retries with exponential backoff up to 8 times. |

## Existing Aligned Contracts

### 1. Withdrawal Status Events (`POST /api/v1/notifications/withdrawal-events`)

Status: Contract matches. Ready once `WalletNotificationAuth:ServiceKey` is configured.

WalletService emits this event when a withdrawal transitions to `Approved`, `Rejected`, `Completed`, or `Failed`. It does not emit for `StartProcessing`. WalletService now sanitizes `displayReason` (max 500 chars), `transactionId` (max 100 chars), and `traceId` (max 100 chars) by collapsing newlines, tabs, and other control characters into single spaces so multi-line admin notes never trigger HTTP 400 rejections.

```json
{
  "sourceEventId": "withdrawal:10000000-0000-4000-8000-000000000001:Completed",
  "withdrawalId": "10000000-0000-4000-8000-000000000001",
  "recipientUserId": "20000000-0000-4000-8000-000000000001",
  "status": "Completed",
  "confirmedAt": "2026-11-29T08:00:00Z",
  "displayReason": null,
  "transactionId": "BANK-REF-001",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

### 2. Auction Deposit Hold Events (`POST /api/v1/notifications/auction-deposits`)

Status: Contract matches, disabled by default in WalletService (`Services:Notification:SendAuctionDepositEvents = false`).

WalletService keeps this route off by default because AuctionService also emits auction deposit notifications with different event IDs, which would notify bidders twice. If the team decides WalletService should be the sole producer for confirmed deposit state changes (`Held`, `Released`, `Captured`, `Forfeited`, `Refunded`), disable the duplicate deposit calls in AuctionService first and then set `Services:Notification:SendAuctionDepositEvents = true` in WalletService. WalletService caps `traceId` to 100 characters with no control characters on all four hold operations.

## Manual Verification Checklist

1. Set the same 32+ byte secret in NotificationService (`WalletNotificationAuth__ServiceKey`) and WalletService (`NOTIFICATION_SERVICE_KEY`), then restart both services.
2. Reject a pending withdrawal with a multi-line admin note. Confirm NotificationService returns HTTP 200, creates one `WithdrawalResult` in-app notification with a single-line reason, and WalletService records `NotificationDelivered`.
3. Replay the exact same withdrawal request payload with a different `traceId`. Confirm NotificationService returns HTTP 200 with `isReplay: true` and the same `notificationId`.
4. Complete a Stripe test top-up so the webhook or reconciliation worker settles it. Confirm `POST /api/v1/notifications/wallet-topups` returns HTTP 200, creates one in-app notification for `recipientUserId`, and WalletService records `NotificationDelivered`.
5. Replay the same `wallet-topup:{topupId}:succeeded` payload with a different `traceId` (expect HTTP 200, `isReplay: true`) and then with a modified `amount` (expect HTTP 409).
