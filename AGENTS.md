# AGENTS — job-platform-notif-svc

> Notification microservice (PBL6-35, SRS NOTIF-01). Consumes `application-events` from Kafka and delivers idempotent email notifications via SMTP/MailHog. Git: `job-platform-docs/.github/git-strategy.md` (`feature/* → main`).

## Mise activation

Activate `mise` for bare `dotnet` without `mise exec`:

| Shell | Add to config file | Activate |
|-------|--------------------|----------|
| `bash` | `~/.bashrc` or `~/.bash_profile` | `eval "$(mise activate bash)"` |
| `zsh` | `~/.zshrc` | `eval "$(mise activate zsh)"` |
| `fish` | `~/.config/fish/config.fish` | `mise activate fish \| source` |
| `PowerShell` | `$PROFILE` | `mise activate pwsh \| Out-String \| Invoke-Expression` |

Agent uses `mise exec -- dotnet ...` due to non-interactive shell without `mise activate`; humans just use `dotnet` after `mise install`.

## Scope

`PBL6-35` MUST `NOTIF-01` — Email notification delivery triggered by Kafka application-events. `Port 5006` `net10.0` `YARP gateway`. Owner TM2 W4. DB `job_platform_notif` (Postgres: delivery log, email inbox/outbox, Telegram subscriptions, recruiter digest rows).

## Architecture — clean Api/Core/Infrastructure

```
src/Notif.Api            → Web API (Program.cs, /health, /api/notifications/history)
src/Notif.Core           → Domain (NotificationLog entity, INotificationService, EmailTemplates)
src/Notif.Infrastructure → Data (NotifDbContext, Migrations) + Services (SmtpEmailSender, LoggerEmailSender) + Workers (ApplicationEventsConsumer)
tests/Notif.Tests        → xunit (some tests need PostgreSQL: `TEST_POSTGRES` or localhost:5432)
NotifService.sln         → mise run build/test
```

Schema migration is a separate deploy step: `dotnet Notif.Api.dll migrate` (`Bootstrap/MigrateCommand.cs`, compose service `notif-migrate`). The web host never migrates on startup.

Dependency: `Api → Infrastructure → Core → SharedKernel` (`PackageReference JobPlatform.SharedKernel 0.5.0` via the GitHub Packages feed in `nuget.config`, never `ProjectReference` per `master-plan.md:132`). `MAINT-01` clean arch.

## SRS mapping (NOTIF-01)

- `ApplicationEventsConsumer` — Consumes `application-events` topic (group `notif-svc`, the default for `KAFKA_GROUP_NOTIF`):
  - `application.submitted` → recruiter digest (NOTIF-01-03). The event's `recruiterId` (SharedKernel 0.5.0) is stored as a row in `recruiter_application_notices` (one per application, so a replay counts once). `RecruiterDigestWorker` checks every minute; a recruiter is due when their oldest unsent row has waited `RECRUITER_DIGEST_MINUTES` (default 30), and gets one email listing each job with its count, linked to `/recruiter/jobs/{id}/applications` under `NOTIF_BASE_URL`. Sent through `NotificationDelivery` (event type `recruiter.digest`, key = oldest row id). Events without `recruiterId` are skipped as before.
  - `application.status_changed` / `application.updated` → applicant email (NOTIF-01-01), address from auth-svc by `ApplicantId`.
  - Unknown or poison messages: `MessageOutcome.Skip` (offset committed, no retry loop).
  - Idempotency: unique index on `(ApplicationId, EventType, IdempotencyKey)` in `notification_logs`; application notifications default the key to the status snapshot, while `JobEventsConsumer` uses the envelope event id. Concurrent delivery handled via Postgres `23505` unique-violation catch.
- `JobEventsConsumer` — Consumes `job-events` topic (group `notif-svc-job`, the default for `KAFKA_GROUP_JOB_NOTIF`; **must stay distinct** from the application consumer's `notif-svc` group) for admin approval emails. **Gated by `NOTIF_JOB_EVENTS_ENABLED` (off by default)**: `JobUpdatedEvent` carries no recruiter address and no `previousStatus` transition yet, so enabling it in production needs the PBL6-35 recipient lookup plus the job-svc contract change. When enabled it only mails on a real transition (`Active` from another status = approved, `Rejected` from another status = rejected); an edit of an already-live job is silent. Missing `previousStatus`/`rejectionReason` are read from the raw envelope so the shared contract can grow without a package bump. Idempotency is per Kafka event (envelope `eventId`), so redelivery is deduped but a later `Rejected`/`Active` transition for the same job still emails.
- `GET /api/notifications/history` (NOTIF-01-06) — Paginated delivery log (PII), scoped to the caller authenticated via an RS256 access token from auth-svc (`Jwt:MetadataAddress` / `Jwt__MetadataAddress` JWKS discovery, `Jwt__Issuer`, `Jwt__Audience`, 30 s clock skew; startup fails when `Jwt:MetadataAddress` is missing). Non-admin callers see only entries addressed to their own email; `Admin` sees the full log. `X-Internal-Token == NOTIF_HISTORY_TOKEN` (constant-time, mandatory outside Development) is a second-factor machine credential honoured only together with `Admin`. Header-based identity (`X-User-Id`/`X-User-Role` via `GatewayIdentityMiddleware`) is trusted **only** in `Development` when `DEV_AUTH_ENABLED=true` and only when the request carries no authenticated JWT; setting `DEV_AUTH_ENABLED=true` outside `Development` fails startup immediately.
- `GET /health` — `{"status":"ok","service":"notification"}`. `GET /health/ready` checks the database (503), plus Kafka and SMTP (degraded) when configured.
- Logging: Serilog, compact JSON outside Development, `X-Correlation-Id` reused or generated and echoed; headers and bodies are never logged.
- SonarCloud (optional): CI runs it only when the `SONAR_TOKEN` secret exists; `SONAR_ORGANIZATION` / `SONAR_PROJECT_KEY` repo variables override the defaults.

## Telegram job alert bot (PBL6-63, SRS TELE-01)

- `POST /api/notifications/telegram/webhook` — Telegram webhook. Requires header `X-Telegram-Bot-Api-Secret-Token == TELEGRAM_WEBHOOK_SECRET` (constant-time compare). Missing or wrong secret, or the bot not configured → `401`, nothing processed. Any authenticated update → `200`.
- Commands: `/start`, `/help` (welcome and command list), `/subscribe`, `/unsubscribe`. In groups, `/cmd@BotName` is accepted. Other `/…` commands get the help text; plain text is ignored.
- Subscriptions: table `telegram_subscriptions` (`ChatId` bigint, unique; `IsActive`). Unsubscribe deactivates the row; re-subscribe reactivates it.
- `TelegramBroadcaster.BroadcastAsync(text)` sends plain text to every active chat and returns `{Sent, Failed}`. A failed chat is counted and skipped. Nothing calls it yet; wiring it to job events is a follow-up.
- Bot API calls go through `TelegramBotClient` (plain `HttpClient`, not `IHttpClientFactory`, so the token-bearing URL is not logged).

Config (all from env, never committed):

| Key | Required | Notes |
|-----|----------|-------|
| `TELEGRAM_BOT_TOKEN` | to enable | Token from BotFather. Unset → bot off. |
| `TELEGRAM_WEBHOOK_SECRET` | with token | 1–256 chars of `A-Z a-z 0-9 _ -`. Startup fails if missing. |
| `TELEGRAM_API_BASE_URL` | with token | Absolute URL, e.g. `https://api.telegram.org`. Startup fails if missing. |

Register the webhook once (placeholders, do not commit real values):

```bash
curl -X POST "<TELEGRAM_API_BASE_URL>/bot<TELEGRAM_BOT_TOKEN>/setWebhook" \
  -d "url=<PUBLIC_BASE_URL>/api/notifications/telegram/webhook" \
  -d "secret_token=<TELEGRAM_WEBHOOK_SECRET>"
```

Not implemented: keyword subscriptions, multiple subscriptions per chat, `/list`, `/language`, Vietnamese messages, rate-limit (429) handling, and automatic job alerts.

## Recipient resolution (applicant emails)

`ApplicationEventsConsumer` resolves `application.status_changed` / `application.updated` to the applicant's email by calling auth-svc `GET /api/internal/users/{ApplicantId}/email` directly on the internal network (not via the gateway). Bearer auth with `AUTH_INTERNAL_TOKEN_FOR_NOTIF`; response `{ userId, email }`.

- Found: mail is sent to the returned address.
- 404: warning with the user id only, `Skip`. Nothing is sent.
- Unavailable (transport, timeout, 5xx, 408, 429, bad body): retried in-process with bounded backoff (3 attempts), then `Retry` (Kafka redelivery). A 401/403 is not retried; it logs an error and returns `Retry`.
- There is no fallback address. `NOTIF_DEFAULT_RECIPIENT` is not used for applicant mail.
- `application.submitted`: the recruiter is the event's `recruiterId`, looked up in auth-svc when the digest is due. Lookup unavailable: the rows wait for the next run. Not found: the rows are stamped and dropped without email. No `recruiterId` (producers older than SharedKernel 0.5.0): skipped with a warning.

`JobEventsConsumer` (gated by `NOTIF_JOB_EVENTS_ENABLED`) still uses `NOTIF_DEFAULT_RECIPIENT` / `SMTP_FROM`. It stays off until its recruiter lookup exists.

## Email templates

- `EmailTemplates.SubmittedToRecruiter` — Uses `NOTIF_BASE_URL` env var (injected via `IConfiguration`) for absolute application links. Defaults to `""` (relative) in dev.
- `EmailTemplates.StatusChangedToApplicant` — Plain status update to applicant.

## No hard-coding (STRICT — apply to every file you touch)

**NEVER** embed literal values for any of the following in source code (`.cs`, `.json`, `.yaml`, `.toml`, …):

| Category | Examples of forbidden literals |
|----------|--------------------------------|
| Connection strings | `Host=localhost;Port=5432;Database=job_platform_notif;...` |
| Ports / URLs | `http://localhost:5006`, `5006` |
| Secrets / passwords | plain-text SMTP credentials |
| Email addresses | `recruiter@job-platform.local` (except `appsettings.Development.json`) |

**Always** read from `IConfiguration` / environment variables. Dev-only fallbacks in `appsettings.Development.json` only.

- Required env vars: `DATABASE_URL_NOTIF`, `Jwt__MetadataAddress` (auth-svc OpenID/JWKS discovery URL, required in all environments), `Jwt__Issuer`, `Jwt__Audience`, `KAFKA_BOOTSTRAP_SERVERS`, `KAFKA_TOPIC_APPLICATION_EVENTS`, `KAFKA_GROUP_NOTIF`, `KAFKA_TOPIC_JOB_EVENTS`, `KAFKA_GROUP_JOB_NOTIF`, `NOTIF_JOB_EVENTS_ENABLED`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASS`, `SMTP_FROM`, `NOTIF_DEFAULT_RECIPIENT` (job events only), `NOTIF_HISTORY_TOKEN`, `NOTIF_BASE_URL` (web origin for digest links; without it the email names the page), `RECRUITER_DIGEST_MINUTES` (default 30), `AUTH_SERVICE_URL` (auth-svc base URL, required outside Development), `AUTH_INTERNAL_TOKEN_FOR_NOTIF` (required outside Development, no default).
- Local dev-auth (optional): `DEV_AUTH_ENABLED=true` (allowed only in `Development` to accept `X-User-Id`/`X-User-Role` headers when no JWT is present; startup fails if set outside `Development`).
- Telegram (optional, PBL6-63): `TELEGRAM_BOT_TOKEN`, `TELEGRAM_WEBHOOK_SECRET`, `TELEGRAM_API_BASE_URL` — see the Telegram section.

## 2026 best practice (NFR `MAINT`)

- `dotnet 10.0.100` `net10.0` `nullable enable` `ImplicitUsings` file-scoped namespace, `ProblemDetails` + `UseExceptionHandler` + `ILogger` JSON `ERROR/WARN/INFO/DEBUG`, `GET /health` per `8-system-architecture.md`.
- `dotnet build --warnaserror` + `dotnet format --verify-no-changes` (mise `build/test/format`), EF `EF10.0.4` + `Npgsql10.0.3`, test coverage `>70%` `MAINT-02`.
- Never commit `.env` (`.gitignore`), `mise run sync-env` single source `../job-platform-infra/envs/.env.dev.example`.

## Workflow

```bash
mise trust && mise install
mise run sync-env
mise run build && mise run test && mise run format
mise run ef-check
mise run run  # http://localhost:5006/health → {"status":"ok","service":"notification"}
```

## Git convention (git-strategy.md)

Branch: `feature/<description>` | `bugfix/<description>` | `hotfix/v<semver>-<desc>` → `main`.

Commits — `<type>(notif): <subject>` (scope always `notif` for this repo):

| Type | Example |
|------|---------|
| `feat` | `feat(notif): add application.submitted email notification` |
| `fix` | `fix(notif): resolve recipient from profile-svc` |
| `refactor` | `refactor(notif): extract email template builder` |
| `test` | `test(notif): add idempotency test for duplicate events` |
| `docs` | `docs(notif): update AGENTS.md with env vars` |
| `chore` | `chore(notif): update SharedKernel package` |
| `ci` | `ci(notif): add Dockerfile and CI workflow` |

PR checklist: Description / How to verify / Checklist `mise run build/test/format/ef-check`.

## Internal email endpoint (app-svc)

`POST /api/internal/email` — service-to-service only, not routed by the gateway. The caller presents
`Authorization: Bearer <NOTIF_INTERNAL_TOKEN>` (constant-time compare, fail closed when unset). Body:
`{to, subject, html, text?, icsFileName?, icsContent?}`; `icsContent` is the raw VCALENDAR text, attached
as `text/calendar`. Used for recruiter-composed email and interview invites/reschedules/cancellations.
`INotificationService` now has an attachment-aware overload; transports that cannot attach fall back to
the plain body. Limits: HTML 200k chars, ICS 256 KB. Returns `202 {sent:true}` or `502`.

Add `NOTIF_INTERNAL_TOKEN` to the notif environment and the same value to app-svc
(`NOTIF_SERVICE_URL=http://notif:5006`).
