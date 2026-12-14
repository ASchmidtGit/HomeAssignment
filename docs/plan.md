# Umsetzungsplan: Damage Assessment Intake Service

Dec 14, 2026 · @Dude

## Ziel und Leitprinzip

Wir bauen in 6 bis 8 Stunden einen mandantenfähigen Intake Service auf .NET 10 mit SQL Server, der korrekt ist, bevor er breit ist. Die Bewertung hängt an drei harten Garantien: Idempotenz unter Parallelität, Mandantentrennung und optimistische Nebenläufigkeit. Diese drei bauen wir zuerst und testen sie gegen echten SQL Server.

- **Stack:** C#, ASP.NET Core (.NET 10 LTS), SQL Server 2022 in Docker, EF Core 10 mit Migrationen, NUnit + Testcontainers.
- **Lieferung:** Git-Repo mit sauberer Commit-Historie, `docker compose up` startet API, DB, Seed und Fake-Webhook-Receiver.
- **Interview:** Ein Request von HTTP bis DB erklären und live erweitern (neues Land, neue Routing-Regel, neuer Status). Die Architektur muss diese drei Erweiterungen billig machen.
- **Regel für die Timebox:** Nach ca. 7 Stunden wird nicht mehr gebaut, sondern README und Kürzungen dokumentiert.

## Phase 0: Architektur festlegen (ca. 45 Minuten)

Vor der ersten Zeile Code legen wir sieben Entscheidungen fest und schreiben sie als ADR-Stichpunkte in `docs/decisions.md`. Alle sieben sind Interview-Themen, die Begründung ist also Teil der Abgabe.

### 1. Projektstruktur: ein API-Projekt mit Feature-Ordnern

Keine Clean Architecture mit vier Projekten, dafür ist die Timebox zu knapp und der Gewinn klein. Stattdessen:

```
src/Intake.Api/
  Domain/          Routing, Lifecycle, Validierung, Normalisierung (pure C#, ohne EF)
  Features/        Endpunkte pro Use Case (Intake, Documents, Transitions, Read, History)
  Infrastructure/  DbContext, Migrationen, Seed, Outbox-Worker, Auth, ProblemDetails
tests/Intake.Tests/  Unit-Tests für Domain, Integrationstests mit Testcontainers
docs/              Plan, Entscheidungen, Prompts
```

- Minimal APIs mit `MapGroup`, ein Endpunkt pro Datei. Ein Request ist so im Interview von oben nach unten lesbar.
- Routing und Lifecycle sind pure Klassen (`RoutingEngine`, `LifecycleStateMachine`). Neue Regel oder neuer Status ist eine Änderung an genau einer Stelle plus Test.
- Die Uhr kommt über `TimeProvider` (in .NET eingebaut), im Test `FakeTimeProvider`.

### 2. Idempotenz unter Nebenläufigkeit: Unique-Index statt Lock

Die Datenbank ist der Schiedsrichter. Ein Unique-Index auf `(CorporationId, ExternalOrderId)` erlaubt genau eine Zeile, auch über mehrere Instanzen.

1. Validieren. Fehler ergibt 400, noch vor jeder Idempotenzprüfung.
2. Normalisieren und Fingerprint bilden: SHA-256 über eine kanonische Form (getrimmte ID, Betrag als `decimal` mit 2 Stellen, Dokumente als sortierte, deduplizierte Menge, `isEmergency` mit Default).
3. Fast Path: existiert die Zeile schon, Fingerprint vergleichen und 200 oder 409 antworten.
4. Sonst in einer Transaktion Request, erster Audit-Eintrag und Outbox-Event einfügen.
5. Schlägt das Insert mit SQL-Fehler 2601/2627 fehl, hat ein paralleler Request gewonnen. Rollback, Zeile neu lesen, Fingerprint vergleichen, 200 oder 409.

Der Fingerprint und die Originaldaten werden beim Anlegen gespeichert und nie geändert. So gilt der Vergleich gegen die eingereichten Daten, nicht gegen den aktuellen Zustand. Grenze der Garantie (README): sie gilt nur pro Corporation und `externalOrderId`, ein Konfigurationswechsel ändert die Route einer Wiederholung nicht, und ein Client, der nach einem Timeout mit geänderten Daten wiederholt, bekommt 409.

### 3. Outbox und Webhook-Worker

Events landen im selben `SaveChanges` wie die Änderung, in der Tabelle `OutboxEvents`. Ein `BackgroundService` pro Instanz liefert sie aus.

- **Claimen ohne Doppelvergabe:** `UPDATE TOP (n) ... WITH (ROWLOCK, READPAST, UPDLOCK) OUTPUT inserted.*` setzt ein Lease (`LockedUntilUtc`). Zwei Worker greifen nie dieselbe Zeile; stürzt einer ab, läuft das Lease aus und das Event wird erneut zugestellt (at-least-once).
- **Fairness zwischen Mandanten:** Pro Runde höchstens k Events pro Corporation claimen, Gruppen parallel zustellen, `HttpClient`-Timeout von 5 Sekunden. Ein langsamer Webhook blockiert nur seine eigene Gruppe.
- **Retry:** 5 Versuche gesamt, Backoff 10 s, 30 s, 2 min, 10 min mit Jitter, danach Status `Failed`, Zeile bleibt.
- **Kein Webhook konfiguriert:** Event wird beim Schreiben direkt `NotApplicable`.
- **Reihenfolge:** keine harte Garantie pro Request. Der Payload trägt eine `sequence` (Version des Requests), damit Empfänger sortieren und Duplikate erkennen können. Siehe offene Entscheidungen.

### 4. Migrationen bei mehreren Instanzen

EF-Core-Migrationen, versioniert im Repo. In `docker compose` läuft ein einmaliger `migrator`-Service (gleiches Image, Startflag `--migrate-and-seed`), die API startet per `depends_on: service_completed_successfully` erst danach. Zusätzlich nimmt EF Core ab Version 9 beim Migrieren auf SQL Server selbst einen Lock, sodass auch parallele Starts nicht kollidieren ([EF Core 9 Breaking Changes](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-9.0/breaking-changes)). Seed-Daten sind idempotent (Insert, falls nicht vorhanden).

### 5. Pagination: Keyset-Cursor

Sortierung `CreatedAtUtc DESC, Seq DESC`, Cursor ist Base64 von `(createdAtUtc, seq)` plus Hash der Filter. Die nächste Seite fragt `WHERE (CreatedAtUtc, Seq) < (cursor)`. Neue Einträge landen immer vor dem Cursor, also wird nichts übersprungen oder doppelt geliefert, auch bei identischem Zeitstempel. Index: `(CorporationId, CreatedAtUtc DESC, Seq DESC)`. Als Tie-Breaker dient eine interne `bigint IDENTITY`-Spalte (`Seq`), die auch Clustered Key ist; die öffentliche `id` bleibt eine Guid. Eine Zeile, die nach dem Lesen einer Seite mit älterem Zeitstempel committet, erscheint auf einer späteren Seite und wird nicht übersprungen.

### 6. ETag und If-Match

SQL-Server-`rowversion` als Concurrency-Token in EF, als ETag nach außen Base64 in Anführungszeichen. Ablauf je ändernder Call: 401, 404 (gefiltert nach Corporation), 428 ohne `If-Match`, 412 bei abweichendem Wert, 400, 409. Das Update läuft mit `WHERE RowVersion = @expected`; verliert ein paralleler Caller, wirft EF `DbUpdateConcurrencyException` und wir antworten 412.

### 7. Mandanten und Fehlerformat

- Auth-Middleware liest `X-Api-Key`, sucht den SHA-256-Hash in `ApiKeys` und setzt einen scoped `TenantContext`. Jede Query filtert über einen EF Global Query Filter auf `CorporationId`; fremde IDs ergeben so automatisch 404.
- Fehler als RFC 9457 Problem Details mit Erweiterung `errorCode` und bei 400 einer Liste `errors` pro Feld.
- Kaputtes JSON und falsche Typen: Body als `JsonDocument` einlesen und selbst validieren, statt dem Model Binder zu vertrauen. So entstehen alle Feldfehler in einem 400 und im selben Format.

## Datenmodell

Acht Tabellen tragen alles; die Konfiguration liegt vollständig in der DB, damit ein neues Land oder eine neue Corporation nur Daten sind.

| Tabelle | Wichtige Spalten | Zweck |
| --- | --- | --- |
| `Corporations` | Id, Name, WebhookUrl (nullable) | Mandant |
| `ApiKeys` | KeyHash, CorporationId | Auth, mehrere Keys pro Mandant für Rotation |
| `Countries` | Code, Currency, DefaultThreshold | Länder-Stammdaten |
| `CorporationCountries` | CorporationId, CountryCode, ThresholdOverride (nullable) | Freigeschaltete Länder und Override |
| `CorporationExpertDamageTypes` | CorporationId, DamageType | Always-Expert-Liste |
| `AssessmentRequests` | Seq, Id, CorporationId, ExternalOrderId, Status, Route, RoutingReason, Documents (JSON), Originaldaten, Fingerprint, CreatedAtUtc, UpdatedAtUtc, RowVersion | Kernaggregat; Unique-Index (CorporationId, ExternalOrderId) |
| `AuditEntries` | Id, RequestId, AtUtc, Trigger, StatusBefore/After, RouteBefore/After | Append-only Historie |
| `OutboxEvents` | Id, CorporationId, RequestId, Type, Sequence, OccurredAtUtc, Status, Attempts, NextAttemptAtUtc, LockedUntilUtc, LastError | Webhook-Outbox |

- Dokumente als JSON-Spalte (Liste mit Duplikaten, max. 20). Eine eigene Tabelle bringt hier keinen Mehrwert.
- `missingDocuments` wird aus Route und Dokumenten berechnet, nicht gespeichert.
- `AuditEntries` bekommt nur Inserts. Für Production zusätzlich `DENY UPDATE, DELETE` für den App-User (README).
- Enums als `nvarchar` gespeichert, damit DB-Daten lesbar sind und ein neuer Status keine Zahlenzuordnung braucht.

## Umsetzungsphasen

Zehn Phasen in fester Reihenfolge, zusammen ca. 7,5 Stunden. Nach jeder Phase ein Commit mit sprechender Message; die Historie wird gelesen.

1. **Architektur festlegen (0:45).** Die sieben Entscheidungen oben in `docs/decisions.md`, Plan und Prompts nach `docs/`.
2. **Skelett und Infrastruktur (0:45).** Solution, `Dockerfile`, `docker-compose.yml` mit SQL Server, Migrator und API, Health-Endpoint (`/health` mit DB-Check), OpenAPI, Serilog mit JSON-Ausgabe, Correlation-ID-Middleware (`X-Correlation-Id` lesen oder erzeugen, in Log-Scope und Response). Testprojekt mit Testcontainers läuft grün mit einem Smoke-Test.
3. **Datenmodell, Migration, Seed (0:30).** Tabellen aus dem Datenmodell, erste Migration, idempotenter Seed für Corporation A und B inkl. Keys, Länder, Override, Expert-Listen, Webhook-URLs auf den Fake Receiver.
4. **Auth, Tenant, Problem Details (0:30).** API-Key-Middleware, `TenantContext`, Global Query Filter, zentrale Fehlerbehandlung mit Error-Codes.
5. **Intake: Validierung und Routing (1:15).** Eigener JSON-Validator mit gesammelten Feldfehlern, `RoutingEngine` mit Unit-Tests für alle Routen und Grenzen, Endpoint mit 201, `Location` und `ETag`.
6. **Idempotenz und Nebenläufigkeit (0:45).** Fingerprint, Unique-Index-Pfad, Duplicate-Key-Handling, Paralleltest mit 20 gleichzeitigen Requests.
7. **Lifecycle, ETag, Audit (1:00).** `LifecycleStateMachine`, Endpunkte für Dokumente und Transitions, Prüfreihenfolge 404, 428, 412, 400, 409, History-Endpoint, Test für zwei parallele Transitions.
8. **Lesen und Pagination (0:30).** Einzelabruf, Liste mit Filtern und Keyset-Cursor, Test mit Inserts zwischen den Seiten.
9. **Outbox und Worker (0:45).** Event-Schreiben in den bestehenden Transaktionen, Worker mit Lease, Retry, Fairness, Fake Receiver (kleine Minimal-API im Compose, die konfigurierbar mit 500 oder Verzögerung antwortet).
10. **README und Abschluss (0:45).** Alle Pflichtpunkte des README, Kürzungen, KI-Abschnitt, letzter Durchlauf von `docker compose up` und `dotnet test` auf sauberem Checkout.

Puffer: Phase 1 und 10 sind fix. Wenn Phase 7 länger dauert, wird in Phase 9 gekürzt (siehe Kürzungen), nie bei Idempotenz oder Tests.

## Teststrategie

Zwei Ebenen reichen: Unit-Tests für die reine Fachlogik und Integrationstests über HTTP gegen echten SQL Server. Alles läuft mit `dotnet test`.

- **Unit (schnell, viele Fälle):** `RoutingEngine` (jede Regel, Schwellwert genau auf und knapp unter der Grenze, Override von B für DE, Always-Expert), fehlende Dokumente in allen Kombinationen, Validator (mehrere Feldfehler, `incidentDate` genau 3 Jahre zurück gültig, einen Tag davor ungültig, morgen ungültig), Fingerprint-Normalisierung, `LifecycleStateMachine` als Tabelle aller erlaubten und verbotenen Übergänge.
- **Integration (`WebApplicationFactory` + Testcontainers MsSql):** ein Container pro Testlauf, Respawn oder eindeutige `externalOrderId` pro Test zur Isolation. `FakeTimeProvider` wird über DI injiziert.
- **Nebenläufigkeit:** 20 identische Intakes per `Task.WhenAll`, Assertion genau ein 201, 19 mal 200, eine Zeile. Zwei Transitions mit demselben ETag, genau eine 200, eine 412.
- **Pagination:** Seite 1 lesen, neue Requests mit gleichem Zeitstempel einfügen, restliche Seiten lesen, Menge der IDs ohne Lücken und Duplikate.
- **Outbox:** Event existiert nach Intake in derselben Transaktion; Worker gegen einen Test-Receiver (`HttpMessageHandler`-Stub oder WireMock.Net), der erst 500 und dann 200 liefert; Uhr vorspulen, Retry prüfen.

Bewusst nicht getestet (README): Lasttests, Verhalten bei DB-Ausfall, mehrere echte Worker-Prozesse gegeneinander, Ende-zu-Ende über `docker compose`.

## Priorisierung und bewusste Kürzungen

Gekürzt wird von unten nach oben; alles unter „Must“ ist nicht verhandelbar.

| Priorität | Umfang | Kürzbar? |
| --- | --- | --- |
| Must | Intake mit Validierung, Routing, Idempotenz inkl. Paralleltest | Nein |
| Must | Mandantentrennung, 401/404, Problem Details mit Error-Codes, Prüfreihenfolge | Nein |
| Must | Lifecycle, Dokumente, ETag mit 428/412, Audit-History | Nein |
| Must | Migrationen, Seed, `docker compose up`, `dotnet test` mit echter DB | Nein |
| Must | README mit allen Pflichtpunkten | Nein |
| Should | Liste mit Keyset-Pagination und Filtern | Filter `createdFrom/To` zuletzt |
| Should | Outbox in derselben Transaktion, Worker mit Retry | Backoff fest statt mit Jitter |
| Could | Fairness pro Mandant im Worker | Ja: einfache parallele Zustellung mit Timeout, Rest im README |
| Could | Fake Receiver als eigener Compose-Service | Ja: nur Test-Receiver, Seed-URL zeigt auf einen Dummy |
| Could | Feinschliff (OpenAPI-Beispiele, Rate Limiting, Key-Hashing) | Ja: Keys im Klartext im Seed, Hashing als Production-Punkt |

Ausdrücklich weggelassen und im README begründet: Key-Verwaltung und Rotation per API, Metriken und Tracing über Logs hinaus, Dead-Letter-Replay für fehlgeschlagene Events, Signierung der Webhooks (HMAC).

## README und Interview-Vorbereitung

Das README entsteht während der Arbeit, nicht am Ende: jede Phase ergänzt ihren Abschnitt in Stichpunkten.

**Pflichtabschnitte im README**

- [ ] Voraussetzungen (.NET SDK-Version, Docker), Build, Test, Run
- [ ] Designentscheidungen mit verworfenen Alternativen (aus `docs/decisions.md`)
- [ ] Idempotenz unter Nebenläufigkeit und ihre Grenzen
- [ ] Migrationen und Start mehrerer Instanzen
- [ ] Error-Codes, `routingReason`-Werte, Audit-Trigger-Namen als Tabellen
- [ ] Event-Reihenfolge und Verhalten mehrerer Worker
- [ ] Weggelassenes und Production-Themen (Key-Speicherung in Key Vault mit gehashten Keys und Rotation über zwei aktive Keys, Observability, Skalierung des Workers)
- [ ] Teststrategie und bewusst Ungetestetes
- [ ] KI-Nutzung inkl. eines konkreten KI-Fehlers und wie er auffiel; Plan und Prompts in `docs/`

**Vorschlag für Codes und Namen** (final im README)

- `routingReason`: `Emergency`, `ThresholdExceeded`, `AlwaysExpertDamageType`, `RequiredDocumentsPresent`, `DocumentsMissing`, `DocumentsCompleted` (nach späten Dokumenten)
- Audit-Trigger: `Created`, `DocumentsAdded`, `Start`, `Complete`, `Cancel`
- Error-Codes: `validation_failed`, `unauthorized`, `not_found`, `idempotency_conflict`, `invalid_transition`, `precondition_required`, `precondition_failed`, `invalid_cursor`

**Interview-Erweiterungen vorab durchspielen**

- Neues Land: nur ein Insert in `Countries` und `CorporationCountries`, kein Code. Einmal live vorführbar.
- Neue Routing-Regel: Regeln als geordnete Liste von `IRoutingRule` in der `RoutingEngine`, neue Regel an der richtigen Stelle einhängen plus Unit-Test.
- Neuer Status (z. B. `OnHold`): Status-Enum, eine Zeile in der Transitionstabelle der State Machine, neuer Trigger, Test. Da Enums als String gespeichert sind, braucht es keine Migration.
- Einen Intake-Request im Debugger von Middleware über Validator, Routing, Transaktion bis zum SQL in den Logs durchgehen.

## Offene Entscheidungen

Die .NET-Version ist entschieden, vier Punkte stimmen wir vor Phase 2 ab; für jeden steht eine Empfehlung, mit der der Plan oben bereits rechnet.

| Thema | Empfehlung | Alternative |
| --- | --- | --- |
| .NET-Version | Entschieden: .NET 10 LTS mit EF Core 10, weil .NET 8 seit 10.11.2026 keinen Support mehr hat | .NET 8 mit EF Core 9, erfüllt die Vorgabe wörtlich |
| Event-Reihenfolge | Keine harte Garantie, `sequence` im Payload | Strikt pro Request: Worker nimmt nur das älteste offene Event je Request, ein hängendes Event blockiert die folgenden |
| Validierung | Eigener Validator auf `JsonDocument` | FluentValidation plus eigener Umgang mit Binder-Fehlern |
| Migrationen | Eigener `migrator`-Service in Compose | Migration beim API-Start, abgesichert durch den EF-Lock |
| Projektstruktur | Ein API-Projekt mit Feature-Ordnern | Getrennte Projekte für Domain, Infrastruktur, API |

Quellen: [.NET 8 und 9 End of Support](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/), [.NET Support Policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), [EF Core 9 Breaking Changes (Migrations-Lock)](https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-9.0/breaking-changes).
