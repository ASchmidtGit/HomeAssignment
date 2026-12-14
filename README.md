# Damage Assessment Intake Service

Multi-tenant ASP.NET Core service that accepts damage-assessment requests from insurers,
validates and routes them, tracks their lifecycle and notifies insurers by webhook.

> Work in progress. Design decisions: [docs/decisions.md](docs/decisions.md). Plan: [docs/plan.md](docs/plan.md).

## Prerequisites

- .NET SDK 10.0 (pinned in `global.json`, roll-forward to the latest feature band)
- Docker with Docker Compose v2

## Run

```bash
docker compose up --build
```

Starts SQL Server 2022, a one-shot `migrator` (applies EF Core migrations and the demo seed, then exits)
and the API on http://localhost:8080.

| Endpoint | Purpose |
| --- | --- |
| `GET /health` | Liveness plus database check |
| `GET /openapi/v1.json` | OpenAPI document |

Every response carries `X-Correlation-Id` (taken from the request or generated). Logs are JSON on stdout
and include the correlation id.

## Test

```bash
dotnet test
```

Integration tests start a real SQL Server in Docker via Testcontainers; no in-memory database is used.

## Repository layout

```
src/Intake.Api/
  Domain/          Routing, lifecycle, validation, normalisation (plain C#, no EF, no HTTP)
  Features/        One folder per use case: endpoint + handler
  Infrastructure/  DbContext, migrations, seed, outbox worker, auth, problem details, logging
tests/Intake.Tests/  Unit tests for Domain, integration tests over HTTP against SQL Server
docs/              Plan, architecture decisions, AI prompts
```
