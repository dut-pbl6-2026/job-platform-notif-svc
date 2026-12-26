# job-platform-notif-svc

Notification service of the Vietnam Job Platform: .NET 10 API on port 5006 that sends application emails from Kafka events, handles two-way application email and runs a Telegram bot.

## Run

Prerequisites: `mise`, PostgreSQL, a running auth-svc, and `GITHUB_TOKEN` with `read:packages` (SharedKernel comes from GitHub Packages).

```bash
mise trust && mise install
export Jwt__MetadataAddress=http://localhost:5001/.well-known/openid-configuration
export DATABASE_URL_NOTIF='<Npgsql connection string>'
mise exec -- dotnet run --project src/Notif.Api -- migrate
mise run run    # http://localhost:5006/health
```

## Test

Some tests need PostgreSQL on `localhost:5432` (or set `TEST_POSTGRES`).

```bash
mise run test
mise run format
mise run ef-check
```

## Configuration

The service reads process environment variables, not `.env`.

| Variable | Purpose |
|----------|---------|
| `Jwt__MetadataAddress` | auth-svc discovery URL. Required. |
| `DATABASE_URL_NOTIF` | Npgsql connection string. Required outside Development. |
| `KAFKA_BOOTSTRAP_SERVERS` | Needed to consume events. |
| `SMTP_HOST`, `SMTP_PORT`, `SMTP_FROM` | Without `SMTP_HOST`, emails are only logged. |
| `AUTH_SERVICE_URL`, `AUTH_INTERNAL_TOKEN_FOR_NOTIF` | Recipient lookup. Required outside Development. |

All other variables: [AGENTS.md](AGENTS.md).

## More

- [Full stack](https://github.com/dut-pbl6-2026/job-platform-infra#readme)
- [Requirements](https://github.com/dut-pbl6-2026/job-platform-docs/blob/main/docs/srs/en/3-must-have-fr.md)
