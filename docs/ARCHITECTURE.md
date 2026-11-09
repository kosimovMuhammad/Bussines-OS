# Architecture

Business OS is a multi-tenant B2B CRM API for Central Asia: CRM, tasks and time tracking, a unified
inbox (WhatsApp, Telegram, Instagram, email), AI helpers, invoicing/billing, workflows and reporting.

This document replaces the original NestJS/Prisma design notes (removed from the repo; still in git
history). Only ideas that remain valid for the .NET backend are kept. Where a statement was carried
over from the old design and not re-verified against the code, it is marked *(design intent)*.

## Solution layout (`apps/api`)

| Project | Role |
|---|---|
| `Domain` | Entities (grouped by area under `Entities/`), enums, small interfaces such as `ITenantScoped`. No dependencies. |
| `Application` | Services (`*Service`), their interfaces, DTOs and FluentValidation validators (`ViewModels/`), abstractions for anything external (`Abstraction/`: `IMailService`, `IInstagramApiClient`, `ITokenCipher`, ...). |
| `Infrastructure` | EF Core `DataContext` and migrations, API clients (Meta, Telegram, Instagram, Gmail, Outlook, Gemini), SMTP, S3/local file storage, SignalR, JWT/Argon2/AES-GCM, hosted background services. |
| `WebApi` | Controllers, `Program.cs`, middleware (exceptions, tenant context), permission filter. |
| `Tests` | xUnit unit tests (SQLite in-memory for data access). |

Dependencies point inward: WebApi -> Application/Infrastructure -> Domain. Application never
references Infrastructure; Infrastructure implements the Application abstractions and is wired in
`Infrastructure/DependencyInjection.cs`.

## Multi-tenancy

- Every tenant-owned entity implements `ITenantScoped` (`CompanyId`). `TenantContextMiddleware` fills
  `ICurrentTenantContext` from the JWT; EF query filters and `TenantSaveChangesInterceptor` apply the
  tenant automatically.
- Services still take `companyId` explicitly for lookups by id, so a wrong id returns "not found"
  instead of another tenant's row.
- Contacts can additionally be branch-scoped (`IBranchScoped`, `IContactBranchScoped`).
- *(design intent)* PostgreSQL Row-Level Security as a second layer is not implemented.

## Authentication and authorization

- JWT access token (short-lived) with `sub`, `companyId`, role claims; refresh token in an httpOnly
  cookie (`COOKIE_SECURE`, `COOKIE_SAMESITE` configurable). Passwords use Argon2.
- RBAC: roles and permissions in the database; `PermissionAuthorizationFilter` checks them per
  action, `[RequireModule(...)]` gates endpoints on the company's subscription plan.
- Fallback authorization policy requires an authenticated user; public endpoints (webhooks, OAuth
  callbacks, health) opt out with `[AllowAnonymous]`.
- Secrets that must be recoverable (OAuth/API tokens) are encrypted with AES-256-GCM
  (`AesGcmTokenCipher`, key derived from `ENCRYPTION_KEY`).

## Integrations and webhooks

| Endpoint | Verification |
|---|---|
| `GET/POST /webhooks/whatsapp` | `hub.verify_token` + `X-Hub-Signature-256` (HMAC-SHA256 of the raw body with the app secret) |
| `GET/POST /webhooks/instagram` | same scheme with the Instagram app secret |
| `POST /webhooks/telegram/{secret}` | secret in path and `X-Telegram-Bot-Api-Secret-Token` header |
| `POST /webhooks/google-calendar` | `X-Goog-Channel-Id` / `X-Goog-Channel-Token` |
| `POST /webhooks/payments/{provider}` | delegated to `IPaymentProvider` |

Inbound message flow (WhatsApp/Instagram/Telegram), a design that still holds:

1. Verify the signature against the **raw** request body.
2. Return `200` immediately (Meta times out after ~20 s) and enqueue the work on
   `IBackgroundTaskQueue`; `QueuedHostedService` runs it in its own DI scope.
3. Idempotency: skip messages whose `ProviderMessageId` was already stored.
4. Match or create the contact, save a `Communication`, push a SignalR event
   (`/hubs/messaging`) and create a notification for the contact owner.

Public base URL: `PUBLIC_URL` is the single source for every OAuth redirect URI and webhook URL
(Google, Microsoft, Instagram). Meta requires public HTTPS, so local development needs a tunnel
with a stable domain.

Instagram uses "Instagram API with Instagram Login": the user authorizes on Instagram's own page,
the callback exchanges code -> short-lived -> long-lived (~60 day) token, which a daily hosted
service refreshes before expiry. The OAuth `state` is HMAC-signed and also carries the UI locale
(en/ru/tj) so the callback redirects to `/{locale}/instagram`. Meta compliance endpoints (public, verified
with `signed_request` + the Instagram app secret): `POST /instagram/deauthorize` and
`POST /instagram/data-deletion` (+ `GET /instagram/data-deletion/status`). Webhooks (Instagram, WhatsApp,
Telegram) share `WebApi/Webhooks/WebhookSecurity` (constant-time compare, raw-byte HMAC, 1 MB body cap);
Meta key sets are validated at startup by `WebhookConfigurationValidator`.

## Background jobs (`Infrastructure/BackgroundJobs`)

`QueuedHostedService` (work queue), `WorkflowSchedulerHostedService` (1 min),
`TaskDueNotificationHostedService` (15 min), `SubscriptionInvoicingHostedService` (1 h),
`InstagramTokenRefreshHostedService` and `WhatsAppTokenRefreshHostedService` (daily). Each tick
creates its own DI scope and catches its own errors.

## AI

`AiService` calls Google Gemini (`GeminiClient`) for quotation generation, natural-language queries
over CRM data and summaries; `AiUsageService` records usage per tenant. The original design's
flow still describes the intent: build context from recent communications, request structured JSON,
persist the result, notify the frontend.

## Time tracking rules (*design intent*, implemented in `TimeEntriesService`)

- One running timer per user across all tasks.
- Durations are computed on the server, never accepted from the client.
- A "currently running" endpoint lets the UI restore timer state after a refresh.

## Security checklist

| Item | Status |
|---|---|
| Argon2 password hashing | done |
| AES-256-GCM for stored tokens | done (key from configuration, no KMS) |
| Webhook signature verification | done for Meta, Telegram, Google |
| CORS restricted to configured origins | done (`CORS_ORIGIN`) |
| Rate limiting | `auth` (5/min per IP), `webhooks` (per IP, 600/min), `ai` (per user, 30/min); see below |
| Audit log of sensitive actions | done (`AuditLogService`) |
| Input validation | FluentValidation per request DTO |
| TLS | terminate at the reverse proxy / tunnel |
| Secrets out of the repository | done (user-secrets / environment variables) |

## Inbound webhooks: durable outbox

WhatsApp, Telegram, Instagram and SMS-callback webhooks are no longer handed to the in-memory `BackgroundTaskQueue`.
The controller verifies the signature/secret, **stores the delivery in `inbound_webhook_events` (Postgres) and only then answers 200**, so a restart can no longer lose a message the provider thinks it delivered.

- `InboundWebhookHostedService` polls the table (1 s when idle) and `InboundWebhookRunner` claims due rows with an atomic `UPDATE`, processes them one at a time in arrival order and marks them `Done`.
- Failures are retried with exponential backoff (5 s doubling, capped at 15 min); after 8 attempts a row is parked as `Failed` (kept 30 days, `lastError` holds the exception). `Done` rows are purged after 7 days.
- A worker that dies mid-row leaves it `Processing` with a 5-minute lease; once the lease expires another pass reclaims it. Several API instances can run side by side.
- Idempotency, two layers: a unique `(provider, dedupeKey)` index (WhatsApp `msg:<wamid>`, Telegram `<secret hash>:<update_id>`, Instagram body hash) stores a provider retry once, and the services themselves skip a `ProviderMessageId` they already processed, so an at-least-once redelivery after a crash cannot duplicate a message.
- Payloads include the Telegram / SMS path secret (the same value already stored on the account row) until the row is purged.
- Still on the in-memory queue (loss on restart is acceptable): notifications, email sending, entity-change/workflow events, Google Calendar push pings.

## Rate limiting

Fixed one-minute windows, answered with `429` in the usual error envelope (`{ statusCode, message, error, retryAfter }` plus a `Retry-After` header).

| Policy | Applies to | Partition | Default | Setting |
|---|---|---|---|---|
| `auth` | login, register, refresh, ... | client IP | 5 / min | `RATE_LIMIT_AUTH_PER_MINUTE` |
| `webhooks` | every unauthenticated `/webhooks/*` provider callback (WhatsApp, Instagram, Telegram, SMS, payments, Google Calendar) | client IP | 600 / min | `RATE_LIMIT_WEBHOOKS_PER_MINUTE` |
| `ai` | every `/ai/*` call | signed-in user (IP if anonymous) | 30 / min | `RATE_LIMIT_AI_PER_MINUTE` |

A value of 0 disables that policy. The webhook limit is deliberately generous: Meta and Telegram retry a 429 later, and the delivery is durable once accepted (see the outbox section), so the aim is to absorb floods of forged requests, not to throttle real traffic.

**Behind a reverse proxy** the socket address is the proxy's, so all clients would share one webhook bucket. Set `TRUST_FORWARDED_HEADERS=true` (honours `X-Forwarded-For` / `-Proto`) only when the API is reachable exclusively through such a proxy; otherwise a client could forge the header and dodge the limit. The limiter runs after authentication because the `ai` policy is per user.

The plan-based AI quota (`GET /ai/usage`, the Gemini daily quota 429s) is separate and unchanged.

## Configuration

See `README.md` and `apps/api/WebApi/user-secrets.example.json`.
