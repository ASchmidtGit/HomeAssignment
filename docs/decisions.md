# Architecture decisions

As of 2026-12-14. Each decision with its reasoning and the alternatives rejected.

## ADR-001: Project structure

**Decision:** One API project (`Intake.Api`) with the folders `Domain/`, `Features/` and `Infrastructure/`, using Minimal APIs. Plus one test project (`Intake.Tests`).

- `Domain/`: routing, lifecycle, validation and normalisation as plain C#, without EF Core and without HTTP. Enforced by convention.
- `Features/`: one folder per use case (Intake, Documents, Transitions, Read, History) with endpoint and handler.
- `Infrastructure/`: DbContext, migrations, seed, outbox worker, auth, problem details.
- Minimal APIs with `MapGroup` and endpoint filters express the required order of checks.

**Rejected:**
- Clean Architecture with 3 to 4 projects: boundaries enforced by the compiler, but at this size mostly indirection (repository interfaces, mapping, more files per use case).
- A separate `Intake.Domain` project: protects the most important boundary through the compiler, but for a service of this size adds little over convention.
- Controllers: equivalent; Minimal APIs are more compact and their filters fit the order of checks well.

## ADR-002: Idempotency under concurrency

**Decision:** A unique index on `(CorporationId, ExternalOrderId)` is the only synchronisation, including across several instances.

Flow in the intake handler:
1. Validate; errors give 400 before any idempotency check.
2. Normalise and build the fingerprint (SHA-256 over a canonical form: trimmed id, amount as `decimal(18,2)`, documents sorted and de-duplicated, `isEmergency` defaulting to `false`).
3. Fast path: if the row exists, compare fingerprints and answer 200 or 409.
4. Otherwise insert the request, the first audit entry and the outbox event in one transaction; success gives 201.
5. Duplicate key (SQL errors 2601/2627): roll back, read the row again, compare fingerprints, answer 200 or 409.

The fingerprint and the normalised original fields are stored as separate columns that never change after the insert. This lets the 409 name the fields that differ.

**Why it holds:** SQL Server makes a second insert on the same key wait until the first transaction ends. A commit gives the second a duplicate-key error; a rollback lets the second insert win. Two rows are impossible.

**Limits:** It applies per corporation and `externalOrderId`. A repeat gets the original route, even after configuration changes, as long as it still validates. Validation runs against the current configuration.

**Rejected:**
- In-process lock: does not work across instances.
- `sp_getapplock` or Serializable: a second synchronisation layer with no benefit; Serializable risks deadlocks through range locks.
- A separate idempotency-key table: `externalOrderId` already is the business key.

## ADR-003: Outbox and webhook worker

**Decision:** A transactional outbox in the table `OutboxEvents`, delivered by one `BackgroundService` per instance.

- **Writing:** in the same `SaveChanges` as the change that causes it (creation, status change). Without a webhook URL the status is `NotApplicable` straight away.
- **Claiming:** `UPDATE TOP (n) ... WITH (ROWLOCK, READPAST, UPDLOCK) OUTPUT inserted.*` sets a lease (`LockedUntilUtc`). Several worker instances never claim the same row; an expired lease is delivered again (at-least-once).
- **Fairness:** at most k events per corporation per round (`ROW_NUMBER() OVER (PARTITION BY CorporationId ORDER BY OccurredAtUtc)`), corporations delivered in parallel. One tenant's backlog or slow webhook does not push other tenants out of the batch.
- **Retry:** 5 attempts in total, backoff of about 10 s, 30 s, 2 min, 10 min with jitter via `NextAttemptAtUtc`; then `Failed`, and the row stays. `HttpClient` timeout of 5 s. Non-2xx, timeouts and connection errors count as failed attempts.
- **Order:** no hard guarantee. Every event carries a `sequence` (the request's integer `Version` after the change, see ADR-006) and its `eventId`, so receivers can sort and discard duplicates.

**Rejected:**
- Sending directly after the commit: events are lost on a crash.
- A message broker: right for production, but does not solve the atomicity problem without an outbox.
- MassTransit/Wolverine outbox: hides the mechanics this task is meant to show.
- Strict order per request: one event in retry blocks later events for up to about 13 minutes.
- Simply claiming the n oldest events: one tenant's backlog delays all the others.

## ADR-004: Migrations and seed

**Decision:** EF Core migrations, versioned in the repository, applied by a separate `migrator` service in `docker compose` (same image, flag `--migrate-and-seed`). The API starts only afterwards, through `depends_on: condition: service_completed_successfully`.

- API instances never migrate themselves; several instances starting at once do not compete for the schema.
- The API needs no DDL rights; migration is a deployment step of its own, as in production.
- Safety net: EF Core (from 9) locks the migration on SQL Server itself. A second migrator waits and finds nothing left to do.
- Rolling deployments: migrations stay backwards compatible (expand/contract), because old and new instances run side by side for a short time.

**Seed kept separate:**
- Reference data (countries, currencies, default thresholds) through `HasData` in the migrations: versioned, and present in tests immediately.
- Demo data (corporations A and B, API keys, overrides, always-expert lists, webhook URLs pointing at the fake receiver) through an idempotent seeder in the migrator. Tests create their own corporations.

**Rejected:**
- `Database.MigrateAsync()` at the start of every API instance: less compose configuration and safe thanks to the EF lock, but DDL rights for every instance and blocked starts during long migrations.
- Everything through `HasData`, or everything in the seeder: couples tests to demo data, or loses versioning of the reference data.

## ADR-005: Pagination

**Decision:** Keyset pagination, ordered by `CreatedAtUtc DESC, Seq DESC`.

- `Seq` is an internal `bigint IDENTITY` column, a unique tie-breaker for equal timestamps; the public `id` stays a Guid.
- Cursor: base64url of `(createdAtUtc, seq, filterHash)`, opaque to the client.
- Next page: `WHERE CreatedAtUtc < @c OR (CreatedAtUtc = @c AND Seq < @s)`.
- Index: `(CorporationId, CreatedAtUtc DESC, Seq DESC)`.
- `filterHash` is a hash over `status`, `route`, `countryCode`, `createdFrom` and `createdTo`. If it does not match the filters of the current request, we answer 400 `invalid_cursor`. The same applies to a cursor that cannot be decoded.
- `pageSize` defaults to 50, maximum 100; larger gives 400.

**Why it is correct:** New requests always sort before the cursor and never shift pages still to come. No entry is skipped or returned twice.

**Rejected:**
- Offset (`Skip`/`Take`): new entries shift the pages, and items appear twice.
- Ordering by `Seq` alone: "newest first" and the time filters refer to `createdAtUtc`.
- Silently accepting a cursor with changed filters: the client misses entries without noticing.

## ADR-006: ETag and optimistic concurrency

**Decision:** An integer column `Version` as the EF concurrency token, starting at 1 and incremented on every change. The ETag is strong and reads `"<Version>"`. The same number is the `sequence` of the events.

Flow for modifying calls (documents, transitions):
1. Check the API key, otherwise 401.
2. Load the request, filtered by corporation, otherwise 404.
3. `If-Match` missing or `*`: 428.
4. `If-Match` differs from the loaded version: 412.
5. Validate the body, otherwise 400.
6. The state machine checks the transition, otherwise 409.
7. Save with `WHERE Id = @id AND Version = @expected`. If the update hits 0 rows (a parallel winner), EF throws `DbUpdateConcurrencyException` and the answer is 412.

Step 7 guarantees that of two parallel calls on the same version exactly one wins; step 4 is the early check.

**Rejected:**
- SQL Server `rowversion`: maintained automatically, but database-wide and hard for receivers to read as an event sequence.
- Accepting `If-Match: *`: would undo the protection against lost updates.

## ADR-007: Tenancy, validation and error format

**Tenancy**
- Middleware reads `X-Api-Key`, computes its SHA-256 and looks the hash up in `ApiKeys`; a match sets a scoped `TenantContext`, otherwise 401. Only the hash is stored. Several keys per corporation allow rotation without downtime.
- EF global query filter on `CorporationId` for `AssessmentRequests`, `AuditEntries` and `OutboxEvents`. Foreign ids find nothing and give 404. The outbox worker runs without a tenant and turns the filter off deliberately with `IgnoreQueryFilters()`.

**Validation**
- The body is read as a `JsonDocument` and checked field by field (type, required, rule). All errors are collected; malformed JSON gives one error on field `$`. No model binding into a DTO, because it stops at the first type error and returns a different format.
- Time-dependent rules use the injected `TimeProvider`.

**Error format:** RFC 9457 problem details with `errorCode` and `correlationId`; on 400 also `errors` as a list of `{ field, code, message }`.

**Rejected:**
- An explicit `Where` in every handler: one forgotten filter would be a data leak.
- `ValidationProblemDetails` (`errors` as a dictionary of messages): no machine-readable codes per field.

## ADR-008: Platform

**Decision:** .NET 10 LTS with EF Core 10 and SQL Server 2022. .NET 8 has been out of support since 2026-11-10; the task allows ".NET 8 or later".

## Proposal: codes and names (final in the README)

- `routingReason`: `Emergency`, `ThresholdExceeded`, `AlwaysExpertDamageType`, `RequiredDocumentsPresent`, `DocumentsMissing`, `DocumentsCompleted`
- Audit triggers: `Created`, `DocumentsAdded`, `Start`, `Complete`, `Cancel`
- Error codes: `validation_failed`, `unauthorized`, `not_found`, `idempotency_conflict`, `invalid_transition`, `precondition_required`, `precondition_failed`, `invalid_cursor`
- Field codes (selection, in `errors[].code`): `required`, `invalid_type`, `invalid_value`, `too_long`, `currency_mismatch`, `country_not_configured`, `amount_not_positive`, `too_many_decimals`, `date_in_future`, `date_too_old`, `too_many_documents`, `documents_empty`

## ADR-009: Rich domain model

**Decision:** `AssessmentRequest` has properties with `private set` and changes only through its own methods (`Create`, `AddDocuments`, `Apply`). Each method checks the lifecycle rule, sets status, route, `Version` and `UpdatedAtUtc`, and returns a `StateChange`.

- Lifecycle rules live in one place and can be tested without a database.
- No handler can forget `Version++`; the ETag protection does not depend on discipline.
- Handlers only describe the flow: load, check, change, save.

**Rejected:** An anaemic model with public setters and logic in the handlers: rules spread out and duplicated, and a forgotten version increment goes unnoticed.

## ADR-010: Routing as an if chain

**Decision:** `RoutingEngine.Decide` checks the five rules as an if chain in the prescribed order; the first match wins.

- With five one-line rules the order is readable at a glance; a new rule is one line plus a test.
- Tests go through `Decide` with every case.

**Rejected:** One class per rule (`IRoutingRule`): more structure than content. Worth it only once rules get their own dependencies, configuration, or a different order per corporation.

## ADR-011: ChangeRecorder for audit and outbox

**Decision:** After every change, handlers explicitly call `ChangeRecorder.Record(request, change, now)`. It creates the `AuditEntry` and, on creation or a status change, the `OutboxEvent` (status `NotApplicable` without a webhook URL). Both are saved in the same `SaveChangesAsync` as the change.

- Visible in the request flow: the handler shows where audit entry and event come from.
- A forgotten call is caught by integration tests that check the audit entry for every modifying endpoint.

**Rejected:** Creating them automatically in an overridden `SaveChangesAsync` from collected changes: impossible to forget, but invisible in the flow and harder to explain.

## ADR-012: Adding documents later, and missing documents

**Decision 1:** `POST /api/assessment-requests/{id}/documents` with an empty list (`{ "documents": [] }`) is rejected with 400, field code `documents_empty`. The task leaves this case open; a call without documents changes nothing, but would create a new version and an audit entry. At intake an empty or missing list stays allowed (default empty).

**Decision 2:** `missingDocuments` is not stored but computed, and is filled only when the route is `ManualReview`:

```csharp
public IReadOnlyList<MissingDocument> MissingDocuments =>
    Route == Route.ManualReview ? DocumentRequirements.Missing(Documents) : [];
```

A request routed to `ExpertReview` without a photo therefore returns `missingDocuments: []`, as the task requires. Adding documents is allowed in `AwaitingDocuments`, `Open` and `InReview`, regardless of the route; in `Completed` and `Cancelled` it gives 409.

**Order of checks at the endpoint:** 401, 404, 428, 412, 400 (`DocumentsRequestValidator`: JSON, entries, empty list, at most 20 in total), 409 (`LifecycleStateMachine.CanAddDocuments`).

## ADR-013: Fake webhook receiver in compose

**Decision:** A small project of its own, `src/FakeWebhookReceiver` (Minimal API, no dependencies), runs as the compose service `fake-receiver` on port 8081. It accepts `POST /hooks/{name}` and keeps the last 500 calls in memory:

- `/hooks/fail` answers 500: shows retries with backoff until `Failed`.
- `/hooks/slow` waits longer than the sender's timeout (`SlowDelaySeconds`, default 10): shows that one slow tenant does not hold up the others.
- Any other name answers 200. The seed points corporation A at `http://fake-receiver:8080/hooks/a` and B at `/hooks/b`.
- `GET /hooks` lists the calls (newest first), `DELETE /hooks` clears the list.

The behaviour depends on the path rather than on configuration, so for a demo you only change a corporation's webhook URL (`UPDATE Corporations SET WebhookUrl = '.../hooks/slow'`) and restart no container.

**Scope:** The automated tests do not use the container. They stub the `HttpMessageHandler` and move the clock forward, so retries and timeouts are deterministic and fast.

**Rejected:** WireMock.Net as a container: more powerful, but responses have to be configured through mapping files, and for three behaviours a mini API of our own is shorter and easier to explain.
