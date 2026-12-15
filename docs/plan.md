# Implementation plan: Damage Assessment Intake Service

Dec 14, 2026 · @Dude

> This plan was written before the architecture discussion. Where it differs from [decisions.md](decisions.md),
> the decisions apply (for example ETag via an integer `Version` instead of `rowversion`, ADR-006, and routing as an
> if chain instead of `IRoutingRule`, ADR-010).

## Goal and guiding principle

We build a multi-tenant intake service on .NET 10 with SQL Server that is correct before it is broad. The assessment rests on three hard guarantees: idempotency under concurrency, tenant isolation and optimistic concurrency. We build these three first and test them against a real SQL Server.

- **Stack:** C#, ASP.NET Core (.NET 10 LTS), SQL Server 2022 in Docker, EF Core 10 with migrations, NUnit + Testcontainers.
- **Delivery:** Git repository with a clean commit history; `docker compose up` starts the API, database, seed and fake webhook receiver.
- **Interview:** Explain one request from HTTP to the database and extend it live (new country, new routing rule, new status). The architecture has to make these three extensions cheap.

## Phase 0: Settle the architecture

Before the first line of code we settle seven decisions and write them as ADR bullet points in `docs/decisions.md`. All seven are interview topics, so the reasoning is part of the submission.

### 1. Project structure: one API project with feature folders

No Clean Architecture with four projects; the timebox is too tight and the gain small. Instead:

```
src/Intake.Api/
  Domain/          Routing, lifecycle, validation, normalisation (pure C#, no EF)
  Features/        Endpoints per use case (Intake, Documents, Transitions, Read, History)
  Infrastructure/  DbContext, migrations, seed, outbox worker, auth, ProblemDetails
tests/Intake.Tests/  Unit tests for Domain, integration tests with Testcontainers
docs/              Plan, decisions, prompts
```

- Minimal APIs with `MapGroup`, one endpoint per file. A request can then be read top to bottom in the interview.
- Routing and lifecycle are pure classes (`RoutingEngine`, `LifecycleStateMachine`). A new rule or a new status is a change in exactly one place plus a test.
- The clock comes through `TimeProvider` (built into .NET), `FakeTimeProvider` in tests.

### 2. Idempotency under concurrency: unique index instead of a lock

The database is the referee. A unique index on `(CorporationId, ExternalOrderId)` allows exactly one row, even across several instances.

1. Validate. Errors give 400, before any idempotency check.
2. Normalise and build the fingerprint: SHA-256 over a canonical form (trimmed id, amount as `decimal` with 2 places, documents as a sorted, de-duplicated set, `isEmergency` with its default).
3. Fast path: if the row already exists, compare fingerprints and answer 200 or 409.
4. Otherwise insert the request, the first audit entry and the outbox event in one transaction.
5. If the insert fails with SQL error 2601/2627, a parallel request has won. Roll back, read the row again, compare fingerprints, answer 200 or 409.

The fingerprint and the original data are stored at creation and never changed. The comparison is therefore against the submitted data, not the current state. Limits of the guarantee (README): it applies only per corporation and `externalOrderId`, a configuration change does not change the route of a repeat, and a client that retries with changed data after a timeout gets 409.

### 3. Outbox and webhook worker

Events are written in the same `SaveChanges` as the change, into the table `OutboxEvents`. One `BackgroundService` per instance delivers them.

- **Claiming without double assignment:** `UPDATE TOP (n) ... WITH (ROWLOCK, READPAST, UPDLOCK) OUTPUT inserted.*` sets a lease (`LockedUntilUtc`). Two workers never take the same row; if one crashes, the lease expires and the event is delivered again (at-least-once).
- **Fairness between tenants:** claim at most k events per corporation per round, deliver the groups in parallel, `HttpClient` timeout of 5 seconds. A slow webhook blocks only its own group.
- **Retry:** 5 attempts in total, backoff 10 s, 30 s, 2 min, 10 min with jitter, then status `Failed`; the row stays.
- **No webhook configured:** the event is written as `NotApplicable` straight away.
- **Order:** no hard guarantee per request. The payload carries a `sequence` (the request's version) so receivers can sort and detect duplicates. See open decisions.

### 4. Migrations with several instances

EF Core migrations, versioned in the repository. In `docker compose` a one-shot `migrator` service runs (same image, start flag `--migrate-and-seed`); the API starts only afterwards via `depends_on: service_completed_successfully`. In addition, EF Core from version 9 takes a lock on SQL Server itself while migrating, so parallel starts do not collide either ([EF Core 9 breaking changes](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-9.0/breaking-changes)). Seed data is idempotent (insert if not present).

### 5. Pagination: keyset cursor

Ordered by `CreatedAtUtc DESC, Seq DESC`; the cursor is base64 of `(createdAtUtc, seq)` plus a hash of the filters. The next page queries `WHERE (CreatedAtUtc, Seq) < (cursor)`. New entries always land before the cursor, so nothing is skipped or returned twice, even with identical timestamps. Index: `(CorporationId, CreatedAtUtc DESC, Seq DESC)`. The tie-breaker is an internal `bigint IDENTITY` column (`Seq`), which is also the clustered key; the public `id` stays a Guid. A row that commits with an older timestamp after a page was read appears on a later page and is not skipped.

### 6. ETag and If-Match

SQL Server `rowversion` as the concurrency token in EF, exposed as an ETag in base64 within quotes. Order per modifying call: 401, 404 (filtered by corporation), 428 without `If-Match`, 412 on a differing value, 400, 409. The update runs with `WHERE RowVersion = @expected`; if a parallel caller loses, EF throws `DbUpdateConcurrencyException` and we answer 412.

### 7. Tenancy and error format

- Auth middleware reads `X-Api-Key`, looks up its SHA-256 hash in `ApiKeys` and sets a scoped `TenantContext`. Every query filters on `CorporationId` through an EF global query filter; foreign ids therefore give 404 automatically.
- Errors as RFC 9457 problem details with the extension `errorCode` and, on 400, a list `errors` per field.
- Malformed JSON and wrong types: read the body as a `JsonDocument` and validate it ourselves instead of relying on the model binder. That way all field errors come in one 400 and in the same format.

## Data model

Eight tables carry everything; the configuration lives entirely in the database, so a new country or a new corporation is just data.

| Table | Key columns | Purpose |
| --- | --- | --- |
| `Corporations` | Id, Name, WebhookUrl (nullable) | Tenant |
| `ApiKeys` | KeyHash, CorporationId | Auth, several keys per tenant for rotation |
| `Countries` | Code, Currency, DefaultThreshold | Country reference data |
| `CorporationCountries` | CorporationId, CountryCode, ThresholdOverride (nullable) | Enabled countries and override |
| `CorporationExpertDamageTypes` | CorporationId, DamageType | Always-expert list |
| `AssessmentRequests` | Seq, Id, CorporationId, ExternalOrderId, Status, Route, RoutingReason, Documents (JSON), original data, Fingerprint, CreatedAtUtc, UpdatedAtUtc, RowVersion | Core aggregate; unique index (CorporationId, ExternalOrderId) |
| `AuditEntries` | Id, RequestId, AtUtc, Trigger, StatusBefore/After, RouteBefore/After | Append-only history |
| `OutboxEvents` | Id, CorporationId, RequestId, Type, Sequence, OccurredAtUtc, Status, Attempts, NextAttemptAtUtc, LockedUntilUtc, LastError | Webhook outbox |

- Documents as a JSON column (list with duplicates, max. 20). A separate table adds nothing here.
- `missingDocuments` is computed from route and documents, not stored.
- `AuditEntries` only receives inserts. For production, additionally `DENY UPDATE, DELETE` for the app user (README).
- Enums stored as `nvarchar`, so database data stays readable and a new status needs no number mapping.

## Implementation phases

Ten phases in a fixed order. After each phase, a commit with a descriptive message.

1. **Settle the architecture.** The seven decisions above in `docs/decisions.md`, plan and prompts in `docs/`.
2. **Skeleton and infrastructure.** Solution, `Dockerfile`, `docker-compose.yml` with SQL Server, migrator and API, health endpoint (`/health` with database check), OpenAPI, Serilog with JSON output, correlation id middleware (read or create `X-Correlation-Id`, put it in the log scope and the response). Test project with Testcontainers runs green with a smoke test.
3. **Data model, migration, seed.** Tables from the data model, first migration, idempotent seed for corporations A and B including keys, countries, override, expert lists, webhook URLs pointing at the fake receiver.
4. **Auth, tenant, problem details.** API key middleware, `TenantContext`, global query filter, central error handling with error codes.
5. **Intake: validation and routing.** Own JSON validator with collected field errors, `RoutingEngine` with unit tests for every route and boundary, endpoint with 201, `Location` and `ETag`.
6. **Idempotency and concurrency.** Fingerprint, unique-index path, duplicate-key handling, parallel test with 20 simultaneous requests.
7. **Lifecycle, ETag, audit.** `LifecycleStateMachine`, endpoints for documents and transitions, order of checks 404, 428, 412, 400, 409, history endpoint, test for two parallel transitions.
8. **Reading and pagination.** Single fetch, list with filters and keyset cursor, test with inserts between pages.
9. **Outbox and worker.** Writing events in the existing transactions, worker with lease, retry, fairness. The fake receiver was brought forward and already exists (`src/FakeWebhookReceiver`, compose service `fake-receiver`, ADR-013); only pointing the seed URLs at it is left.
10. **README and wrap-up.** All required README points, cuts, AI section, a final run of `docker compose up` and `dotnet test` on a clean checkout.

Buffer: phases 1 and 10 are fixed. If phase 7 takes longer, phase 9 is cut (see cuts), never idempotency or tests.

## Test strategy

Two levels are enough: unit tests for the pure business logic and integration tests over HTTP against a real SQL Server. Everything runs with `dotnet test`.

- **Unit (fast, many cases):** `RoutingEngine` (every rule, threshold exactly at and just below the boundary, B's override for DE, always-expert), missing documents in every combination, validator (several field errors, `incidentDate` exactly 3 years back valid, one day earlier invalid, tomorrow invalid), fingerprint normalisation, `LifecycleStateMachine` as a table of all allowed and forbidden transitions.
- **Integration (`WebApplicationFactory` + Testcontainers MsSql):** one container per test run, Respawn or a unique `externalOrderId` per test for isolation. `FakeTimeProvider` is injected through DI.
- **Concurrency:** 20 identical intakes via `Task.WhenAll`, asserting exactly one 201, nineteen 200s and one row. Two transitions with the same ETag: exactly one 200 and one 412.
- **Pagination:** read page 1, insert new requests with the same timestamp, read the remaining pages, check the set of ids has no gaps and no duplicates.
- **Outbox:** the event exists after intake in the same transaction; worker against a test receiver (`HttpMessageHandler` stub or WireMock.Net) that returns 500 first and then 200; move the clock forward, check the retry.

Deliberately not tested (README): load tests, behaviour on database outage, several real worker processes against each other, end to end through `docker compose`.

## Prioritisation and deliberate cuts

Cuts go from the bottom up; everything under "Must" is not negotiable.

| Priority | Scope | Can be cut? |
| --- | --- | --- |
| Must | Intake with validation, routing, idempotency including the parallel test | No |
| Must | Tenant isolation, 401/404, problem details with error codes, order of checks | No |
| Must | Lifecycle, documents, ETag with 428/412, audit history | No |
| Must | Migrations, seed, `docker compose up`, `dotnet test` with a real database | No |
| Must | README with all required points | No |
| Should | List with keyset pagination and filters | `createdFrom/To` filters last |
| Should | Outbox in the same transaction, worker with retry | Fixed backoff instead of jitter |
| Could | Fairness per tenant in the worker | Yes: simple parallel delivery with timeout, the rest in the README |
| Could | Fake receiver as its own compose service | Done (brought forward, ADR-013) |
| Could | Polish (OpenAPI examples, rate limiting, key hashing) | Yes: plain-text keys in the seed, hashing as a production point |

Explicitly left out and explained in the README: key management and rotation through the API, metrics and tracing beyond logs, dead-letter replay for failed events, webhook signing (HMAC).

## README and interview preparation

The README grows during the work, not at the end: each phase adds its section as bullet points.

**Required README sections**

- [ ] Prerequisites (.NET SDK version, Docker), build, test, run
- [ ] Design decisions with rejected alternatives (from `docs/decisions.md`)
- [ ] Idempotency under concurrency and its limits
- [ ] Migrations and several instances starting
- [ ] Error codes, `routingReason` values, audit trigger names as tables
- [ ] Event order and behaviour of several workers
- [ ] What was left out and production topics (key storage in Key Vault with hashed keys and rotation via two active keys, observability, scaling the worker)
- [ ] Test strategy and what is deliberately untested
- [ ] AI usage including one concrete AI mistake and how it was noticed; plan and prompts in `docs/`

**Proposed codes and names** (final in the README)

- `routingReason`: `Emergency`, `ThresholdExceeded`, `AlwaysExpertDamageType`, `RequiredDocumentsPresent`, `DocumentsMissing`, `DocumentsCompleted` (after late documents)
- Audit triggers: `Created`, `DocumentsAdded`, `Start`, `Complete`, `Cancel`
- Error codes: `validation_failed`, `unauthorized`, `not_found`, `idempotency_conflict`, `invalid_transition`, `precondition_required`, `precondition_failed`, `invalid_cursor`

**Rehearse the interview extensions in advance**

- New country: just an insert into `Countries` and `CorporationCountries`, no code. Can be demonstrated live once.
- New routing rule: rules as an ordered list of `IRoutingRule` in the `RoutingEngine`; plug the new rule in at the right place plus a unit test.
- New status (e.g. `OnHold`): status enum, one line in the state machine's transition table, new trigger, test. Since enums are stored as strings, no migration is needed.
- Step through one intake request in the debugger from middleware through validator, routing and transaction to the SQL in the logs.

## Open decisions

The .NET version is decided; we agree on four points before phase 2. Each has a recommendation that the plan above already assumes.

| Topic | Recommendation | Alternative |
| --- | --- | --- |
| .NET version | Decided: .NET 10 LTS with EF Core 10, because .NET 8 has been out of support since 2026-11-10 | .NET 8 with EF Core 9, meets the requirement literally |
| Event order | No hard guarantee, `sequence` in the payload | Strict per request: the worker takes only the oldest open event per request; a stuck event blocks the following ones |
| Validation | Own validator on `JsonDocument` | FluentValidation plus own handling of binder errors |
| Migrations | Separate `migrator` service in compose | Migration at API start, protected by the EF lock |
| Project structure | One API project with feature folders | Separate projects for domain, infrastructure, API |

Sources: [.NET 8 and 9 end of support](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/), [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), [EF Core 9 breaking changes (migration lock)](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-9.0/breaking-changes).
