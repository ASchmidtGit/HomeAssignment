# Damage Assessment Intake Service

Multi-tenant ASP.NET Core service that accepts damage-assessment requests from insurers,
validates and routes them, tracks their lifecycle and notifies insurers by webhook.

> **Status:** the runnable skeleton is built and tested; the business features are fully designed but not yet
> implemented. See [What is built and what is not](#what-is-built-and-what-is-not).
> Design decisions: [docs/decisions.md](docs/decisions.md) · Class diagrams: [docs/class-diagrams.md](docs/class-diagrams.md) ·
> Request flow: [docs/request-flow.md](docs/request-flow.md) · Plan: [docs/plan.md](docs/plan.md)

## What is built and what is not

I ran out of time before implementing the business features. I chose to spend it on getting the architecture
right and on a skeleton that runs end to end against the real database, rather than on a broad implementation
I could not test properly. That follows the brief: a smaller solution that is correct and well reasoned.

### Built and verified

| Area | What exists | How it was checked |
| --- | --- | --- |
| Solution | .NET 10 API and NUnit test project, central package versions, warnings as errors | `dotnet build` |
| Runtime | `docker compose up` starts SQL Server, a one-shot migrator and the API | Run locally: migrator exits 0, API serves `/health` |
| Migrations | EF Core migrations applied by the migrator container, never by API instances (ADR-004) | Compose run |
| Observability | JSON logs (Serilog), correlation id per request (`X-Correlation-Id`, in every log line and every problem response) | Smoke tests, log inspection |
| Errors | RFC 9457 problem details with `correlationId` | Smoke test on an unknown route |
| Health / API docs | `GET /health` with database check, `GET /openapi/v1.json` | Smoke tests |
| Tests | Testcontainers fixture with a real SQL Server, 4 smoke tests | `dotnet test` |
| Fake webhook receiver | Small Minimal API as compose service `fake-receiver` (port 8081): `/hooks/{name}` answers 200, `/hooks/fail` 500, `/hooks/slow` outlasts the sender timeout; `GET /hooks` lists received calls (ADR-013) | Run in compose, every endpoint called with curl |

### Designed, not implemented

Every item below is decided and written down, with alternatives and reasons, in [docs/decisions.md](docs/decisions.md)
(ADR numbers in brackets). Class diagrams and a full sequence diagram of one request exist.

| Area | Design |
| --- | --- |
| Tenancy | `X-Api-Key` hashed and looked up, scoped `TenantContext`, EF global query filter so foreign ids return 404 (ADR-007) |
| Intake validation | Body read as `JsonDocument`, every field checked, all errors in one 400 as `{ field, code, message }` (ADR-007) |
| Routing | One `RoutingEngine.Decide` method, the five rules as an ordered if chain, configuration from the database (ADR-010) |
| Idempotency | Unique index on `(CorporationId, ExternalOrderId)`, fingerprint of the normalised original data, duplicate-key handling for concurrent requests (ADR-002) |
| Lifecycle | Rich `AssessmentRequest` with `AddDocuments` and `Apply`, transition table in `LifecycleStateMachine` (ADR-009, ADR-012) |
| Optimistic concurrency | Integer `Version` as concurrency token and ETag, `If-Match` required, `*` treated as missing (ADR-006) |
| Audit history | Every change returns a `StateChange`; `ChangeRecorder` writes the audit entry in the same transaction (ADR-011) |
| Reading | Keyset pagination on `(CreatedAtUtc, Seq)`, opaque cursor bound to the filters (ADR-005) |
| Notifications | Transactional outbox, background worker claiming with `READPAST` and a lease, fair share per corporation, 5 attempts with backoff, sequence number per event (ADR-003) |

### Not done

- Data model classes, first schema migration and the demo seed (corporations A and B, keys, thresholds, webhook URLs
  pointing at the fake receiver)
- All business endpoints and their tests (routing, validation, idempotency under concurrency, tenant isolation,
  lifecycle with `If-Match`, pagination under inserts, webhook delivery and retry)
- The remaining README sections that depend on the code: final error codes, `routingReason` values and audit trigger
  names are proposed in [docs/decisions.md](docs/decisions.md) but not yet fixed by an implementation

### Order I would continue in

1. Data model, migration and seed
2. API key middleware, tenant filter, problem details with error codes
3. Intake: validation and routing, with unit tests for every route and boundary
4. Idempotency with the parallel-request test (exactly one 201, one row)
5. Lifecycle, `If-Match`, audit history, with the parallel-transition test
6. Reading and pagination
7. Outbox and worker with the fake receiver

## Prerequisites

- .NET SDK 10.0 (pinned in `global.json`, roll-forward to the latest feature band)
- Docker with Docker Compose v2

## Run

```bash
docker compose up --build
```

Starts SQL Server 2022, a one-shot `migrator` (applies EF Core migrations and the demo seed, then exits),
the API on http://localhost:8080 and a fake webhook receiver on http://localhost:8081.

### Watching webhooks

The fake receiver stands in for the insurers' endpoints. Inside compose it is reachable as
`http://fake-receiver:8080`.

| Call | Behaviour |
| --- | --- |
| `POST /hooks/{name}` | Records the call, answers 200 |
| `POST /hooks/fail` | Records the call, answers 500 (retries and `Failed` after 5 attempts) |
| `POST /hooks/slow` | Records the call, waits `FAKE_RECEIVER_SLOW_SECONDS` (default 10) before answering |
| `GET /hooks` | Calls received so far, newest first |
| `DELETE /hooks` | Clears the list |

```bash
curl http://localhost:8081/hooks
```

To see that one slow tenant does not hold up the other, point corporation B at the slow hook and create
requests for both:

```sql
UPDATE Corporations SET WebhookUrl = 'http://fake-receiver:8080/hooks/slow' WHERE Name = 'Corporation B';
```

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

## Design answers

These answers describe the design in [docs/decisions.md](docs/decisions.md). Where something is not implemented
yet, it says so; see [What is built and what is not](#what-is-built-and-what-is-not).

### Idempotency under concurrency, and where the guarantee ends

*Designed (ADR-002), not implemented.*

The only synchronisation is a unique index on `(CorporationId, ExternalOrderId)` in SQL Server. It works across any
number of API instances because the database, not the process, enforces it.

1. The body is validated first. An invalid repeat gets 400, never 200.
2. The submission is normalised (trimmed id, amount as `decimal(18,2)`, documents sorted and de-duplicated,
   `isEmergency` defaulting to `false`) and hashed with SHA-256 into a fingerprint. The fingerprint and the normalised
   original fields are stored and never change after the insert.
3. Fast path: if a row with that key exists, compare fingerprints. Same → 200 with the existing request in its current
   state. Different → 409 `idempotency_conflict`, listing the fields that differ.
4. Otherwise the request, its first audit entry and its outbox event are inserted in one transaction → 201.
5. Two identical requests that both pass the fast path race on the insert. SQL Server makes the second insert wait
   for the first transaction. If the first commits, the second gets a duplicate-key error (2601/2627); the handler
   rolls back, reads the winning row and answers 200 or 409 as in step 3. If the first rolls back, the second wins.
   Two rows for one key are impossible, and only one creation event is ever written.

Where the guarantee ends:

- It is scoped to one corporation and one `externalOrderId`. The same id from two corporations creates two requests.
- It compares the **original** submission, not the current state. A repeat after documents were added or the status
  changed still gets 200 with the current state.
- A repeat keeps the route decided at creation, even if the routing configuration has changed since. But validation
  runs against the current configuration, so a repeat for a country that has since been removed gets 400.
- There is no expiry: the key is remembered for as long as the row exists.
- The fingerprint covers the normalised fields only, so `4200.5` and `4200.50`, or `["Invoice","Invoice"]` and
  `["Invoice"]`, count as the same submission.

### Migrations, and several instances starting at once

*Implemented (ADR-004): the migrator runs today; the schema itself is still the empty first migration.*

Migrations are EF Core migrations, versioned in the repository. They are applied by a separate one-shot `migrator`
service in `docker compose`, using the same image as the API with the flag `--migrate-and-seed`. It applies pending
migrations, runs the idempotent demo seeder, and exits. The API starts only after the migrator has completed
successfully (`depends_on: condition: service_completed_successfully`).

When several instances start at once:

- **API instances** never migrate. They do not compete for the schema and do not need DDL rights. Scaling the API
  (`docker compose up --scale api=3`, once the host port is removed) is safe.
- **Two migrators at once** (for example two deployments overlapping): EF Core 9 and later takes a database-wide
  migration lock on SQL Server. The second migrator waits, then finds nothing left to apply. The seeder checks before
  inserting, so running it twice changes nothing.
- **Rolling deployments**, where old and new API instances run side by side for a moment, need backwards-compatible
  migrations (expand, then contract in a later release). That is a rule for writing migrations, not something the
  tooling enforces.

Reference data (countries, currencies, default thresholds) comes from `HasData` in the migrations. Demo data
(corporations A and B, their keys, overrides and webhook URLs) comes from the seeder, so tests can create their own
corporations without depending on demo data.

### Error codes, `routingReason` values and audit trigger names

*Designed (ADR-007, ADR-010, ADR-011, ADR-012); the names are fixed here but not yet produced by code.*

Every error is an RFC 9457 problem response with `errorCode` and `correlationId`.

| HTTP | `errorCode` | When |
| --- | --- | --- |
| 400 | `validation_failed` | One or more fields are invalid; all of them are listed in `errors` |
| 400 | `invalid_cursor` | The cursor cannot be decoded, or was issued for different filters |
| 401 | `unauthorized` | `X-Api-Key` missing or unknown |
| 404 | `not_found` | Request does not exist or belongs to another corporation |
| 409 | `idempotency_conflict` | Same `externalOrderId`, different submission |
| 409 | `invalid_transition` | The action or document upload is not allowed in the current status |
| 412 | `precondition_failed` | `If-Match` does not match the current version, or a parallel change won |
| 428 | `precondition_required` | `If-Match` missing or `*` |

On 400 `validation_failed`, `errors` is a list of `{ field, code, message }`. Field codes: `required`,
`invalid_type`, `invalid_value`, `too_long`, `currency_mismatch`, `country_not_configured`, `amount_not_positive`,
`too_many_decimals`, `date_in_future`, `date_too_old`, `too_many_documents`, `documents_empty`. Malformed JSON is one
error on field `$`.

`routingReason` names the rule that decided the route. The first matching rule wins:

| Order | Rule | `route` | `routingReason` |
| --- | --- | --- | --- |
| 1 | `isEmergency` is true | `ExpertReview` | `Emergency` |
| 2 | Amount at or above the country's threshold | `ExpertReview` | `ThresholdExceeded` |
| 3 | Damage type is on the corporation's always-expert list | `ExpertReview` | `AlwaysExpertDamageType` |
| 4 | Damage photo plus invoice or cost estimate present | `AutomaticReview` | `RequiredDocumentsPresent` |
| 5 | Otherwise | `ManualReview` | `DocumentsMissing` |
| – | Documents added later complete a `ManualReview` request | `AutomaticReview` | `DocumentsCompleted` |

Audit trigger names (`trigger` in the history; every entry also has status and route before and after):

| Trigger | Written when |
| --- | --- |
| `Created` | The request is created by intake (always the first entry) |
| `DocumentsAdded` | Documents are added, whether or not the status changes |
| `Start` | Transition `Start` |
| `Complete` | Transition `Complete` |
| `Cancel` | Transition `Cancel` |

A repeated intake that returns 200 writes no audit entry, because nothing changed.

### Event order, and the worker with several instances

*Designed (ADR-003), not implemented; the fake receiver to watch it with exists.*

**Order is not guaranteed.** Events for the same request usually arrive in order, but not always. If an event's
delivery fails, it is retried after a backoff (about 10 s, 30 s, 2 min, 10 min), and a later event for the same request
can be delivered in the meantime. A lease that expires after a crash can also deliver an event twice. Delivery is
at-least-once.

To let receivers cope, every event carries:

- `eventId`: unique per event, for discarding duplicates
- `sequence`: the request's version after the change, the same number as the ETag. A receiver keeps the highest
  sequence per request and ignores anything lower.

Strict order per request was rejected: one event stuck in retries would hold back every later event for that
request for up to about 13 minutes.

**Several worker instances.** Every API instance runs the background worker. They share the `OutboxEvents` table
and need no coordination beyond the database:

- A worker claims a batch with `UPDATE TOP (n) ... WITH (ROWLOCK, READPAST, UPDLOCK) OUTPUT inserted.*`, which sets
  a lease (`LockedUntilUtc`). `READPAST` skips rows another worker has locked, so two workers never claim the same
  event and never wait for each other.
- If a worker dies mid-delivery, its lease expires and another worker picks the event up again. That is where
  duplicates come from.
- Each round claims at most k events per corporation (`ROW_NUMBER() OVER (PARTITION BY CorporationId ...)`) and
  delivers corporations in parallel with a 5 s timeout. A tenant with a slow or failing endpoint uses up only its own
  share, so other tenants are not delayed.
- After 5 failed attempts (non-2xx, timeout or connection error) an event is marked `Failed` and kept for inspection.
  A corporation without a webhook URL gets its events written as `NotApplicable`, and they are never sent.

## What AI was used and for what?

I used Claude Code (Pro plan) with the Opus 5.5 model, both in the desktop application and through the VS Code extension.
I used Claude as a software architect to discuss the problem, evaluate possible approaches, and plan the solution and overall architecture.
It was also used to generate the Markdown (.md) files and the initial project skeleton (project setup, basic files, and the .yml configuration).
However, I personally reviewed all generated content and files and made the necessary adjustments.
