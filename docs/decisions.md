# Architekturentscheidungen

Stand: 2026-12-14. Jede Entscheidung mit Begründung und verworfener Alternative.

## ADR-001: Projektstruktur

**Entscheidung:** Ein API-Projekt (`Intake.Api`) mit Ordnern `Domain/`, `Features/`, `Infrastructure/` und Minimal APIs. Dazu ein Testprojekt (`Intake.Tests`).

- `Domain/`: Routing, Lifecycle, Validierung, Normalisierung als reines C#, ohne EF Core und ohne HTTP. Per Konvention durchgesetzt.
- `Features/`: ein Ordner pro Use Case (Intake, Documents, Transitions, Read, History) mit Endpunkt und Handler.
- `Infrastructure/`: DbContext, Migrationen, Seed, Outbox-Worker, Auth, Problem Details.
- Minimal APIs mit `MapGroup` und Endpoint-Filtern bilden die vorgegebene Prüfreihenfolge ab.

**Verworfen:**
- Clean Architecture mit 3 bis 4 Projekten: vom Compiler erzwungene Grenzen, aber für diese Größe vor allem Indirektion (Repository-Interfaces, Mapping, mehr Dateien pro Use Case).
- Separates `Intake.Domain`-Projekt: schützt die wichtigste Grenze per Compiler, bringt bei einem Service dieser Größe aber wenig Mehrwert gegenüber Konvention.
- Controller: gleichwertig, Minimal APIs sind kompakter und mit Filtern gut für die Prüfreihenfolge.

## ADR-002: Idempotenz unter Nebenläufigkeit

**Entscheidung:** Unique-Index auf `(CorporationId, ExternalOrderId)` als einzige Synchronisation, auch über mehrere Instanzen.

Ablauf im Intake-Handler:
1. Validieren; Fehler ergibt 400 vor jeder Idempotenzprüfung.
2. Normalisieren und Fingerprint bilden (SHA-256 über kanonische Form: getrimmte ID, Betrag als `decimal(18,2)`, Dokumente sortiert und dedupliziert, `isEmergency` mit Default `false`).
3. Fast Path: existiert die Zeile, Fingerprint vergleichen und 200 oder 409 antworten.
4. Sonst in einer Transaktion Request, ersten Audit-Eintrag und Outbox-Event einfügen; Erfolg ergibt 201.
5. Duplicate Key (SQL-Fehler 2601/2627): Rollback, Zeile neu lesen, Fingerprint vergleichen, 200 oder 409.

Gespeichert werden der Fingerprint und die normalisierten Originalfelder als eigene, nach dem Insert unveränderliche Spalten. Die 409 kann so die abweichenden Felder nennen.

**Warum es hält:** SQL Server lässt ein zweites Insert auf demselben Schlüssel warten, bis die erste Transaktion endet. Commit ergibt Duplicate Key, Rollback lässt das zweite Insert gewinnen. Zwei Zeilen sind ausgeschlossen.

**Grenzen:** Gilt pro Corporation und `externalOrderId`. Eine Wiederholung erhält die ursprüngliche Route, auch nach Konfigurationsänderungen, solange sie noch validiert. Validierung läuft gegen die aktuelle Konfiguration.

**Verworfen:**
- In-Process-Lock: wirkt nicht über Instanzen.
- `sp_getapplock` oder Serializable: zweite Synchronisationsebene ohne Mehrwert, Serializable mit Deadlock-Risiko durch Range Locks.
- Separate Idempotency-Key-Tabelle: `externalOrderId` ist bereits der fachliche Schlüssel.

## ADR-003: Outbox und Webhook-Worker

**Entscheidung:** Transactional Outbox in der Tabelle `OutboxEvents`, zugestellt von einem `BackgroundService` pro Instanz.

- **Schreiben:** im selben `SaveChanges` wie die auslösende Änderung (Anlage, Statuswechsel). Ohne Webhook-URL direkt Status `NotApplicable`.
- **Claimen:** `UPDATE TOP (n) ... WITH (ROWLOCK, READPAST, UPDLOCK) OUTPUT inserted.*` setzt ein Lease (`LockedUntilUtc`). Mehrere Worker-Instanzen claimen nie dieselbe Zeile; ein abgelaufenes Lease wird erneut zugestellt (at-least-once).
- **Fairness:** pro Runde höchstens k Events je Corporation (`ROW_NUMBER() OVER (PARTITION BY CorporationId ORDER BY OccurredAtUtc)`), Corporations parallel zugestellt. Ein Rückstau oder langsamer Webhook eines Mandanten verdrängt keine anderen Mandanten aus dem Batch.
- **Retry:** 5 Versuche gesamt, Backoff ca. 10 s, 30 s, 2 min, 10 min mit Jitter über `NextAttemptAtUtc`; danach `Failed`, Zeile bleibt. `HttpClient`-Timeout 5 s. Nicht-2xx, Timeout und Verbindungsfehler zählen als Fehlversuch.
- **Reihenfolge:** keine harte Garantie. Jedes Event trägt eine `sequence` (die Integer-`Version` des Requests nach der Änderung, siehe ADR-006) und seine `eventId`, damit Empfänger sortieren und Duplikate verwerfen können.

**Verworfen:**
- Senden direkt nach dem Commit: Eventverlust bei Absturz.
- Message Broker: richtig für Production, löst das Atomaritätsproblem aber nicht ohne Outbox.
- MassTransit/Wolverine-Outbox: versteckt die Mechanik, die hier gezeigt werden soll.
- Strikte Reihenfolge pro Request: ein Event im Retry blockiert Folgeevents bis ca. 13 Minuten.
- Einfaches Claimen der n ältesten Events: Rückstau eines Mandanten verzögert alle anderen.

## ADR-004: Migrationen und Seed

**Entscheidung:** EF-Core-Migrationen, versioniert im Repo, ausgeführt von einem eigenen `migrator`-Service in `docker compose` (gleiches Image, Flag `--migrate-and-seed`). Die API startet per `depends_on: condition: service_completed_successfully` erst danach.

- API-Instanzen migrieren nie selbst; mehrere gleichzeitig startende Instanzen konkurrieren nicht um das Schema.
- Die API braucht keine DDL-Rechte; Migration ist ein eigener Deploy-Schritt wie in Production.
- Sicherheitsnetz: EF Core (ab 9) sperrt die Migration auf SQL Server selbst. Ein zweiter Migrator wartet und findet nichts mehr zu tun.
- Rolling Deployments: Migrationen bleiben abwärtskompatibel (Expand/Contract), weil alte und neue Instanzen kurz parallel laufen.

**Seed getrennt:**
- Stammdaten (Länder, Währungen, Default-Schwellwerte) per `HasData` in den Migrationen: versioniert, in Tests sofort vorhanden.
- Demo-Daten (Corporation A und B, API-Keys, Overrides, Always-Expert-Listen, Webhook-URLs auf den Fake Receiver) über einen idempotenten Seeder im Migrator. Tests legen eigene Corporations an.

**Verworfen:**
- `Database.MigrateAsync()` beim Start jeder API-Instanz: weniger Compose-Konfiguration und dank EF-Lock sicher, aber DDL-Rechte für jede Instanz und blockierte Starts bei langen Migrationen.
- Alles per `HasData` oder alles im Seeder: koppelt Tests an Demo-Daten bzw. verliert die Versionierung der Stammdaten.

## ADR-005: Pagination

**Entscheidung:** Keyset-Pagination, Sortierung `CreatedAtUtc DESC, Seq DESC`.

- `Seq` ist eine interne `bigint IDENTITY`-Spalte als eindeutiger Tie-Breaker bei gleichem Zeitstempel; die öffentliche `id` bleibt eine Guid.
- Cursor: Base64url von `(createdAtUtc, seq, filterHash)`, für den Client opak.
- Folgeseite: `WHERE CreatedAtUtc < @c OR (CreatedAtUtc = @c AND Seq < @s)`.
- Index: `(CorporationId, CreatedAtUtc DESC, Seq DESC)`.
- `filterHash` ist ein Hash über `status`, `route`, `countryCode`, `createdFrom`, `createdTo`. Passt er nicht zu den Filtern der aktuellen Anfrage, antworten wir 400 `invalid_cursor`. Ebenso bei nicht dekodierbarem Cursor.
- `pageSize` Default 50, maximal 100; größer ergibt 400.

**Warum korrekt:** Neue Requests sortieren sich immer vor den Cursor ein und verschieben keine noch folgenden Seiten. Kein Eintrag wird übersprungen oder doppelt geliefert.

**Verworfen:**
- Offset (`Skip`/`Take`): neue Einträge verschieben die Seiten, Elemente erscheinen doppelt.
- Sortierung nur nach `Seq`: "neueste zuerst" und die Zeitfilter beziehen sich auf `createdAtUtc`.
- Cursor mit geänderten Filtern stillschweigend akzeptieren: Client verpasst unbemerkt Einträge.

## ADR-006: ETag und optimistische Nebenläufigkeit

**Entscheidung:** Integer-Spalte `Version` als EF-Concurrency-Token, startet bei 1 und wird bei jeder Änderung erhöht. ETag ist stark und lautet `"<Version>"`. Dieselbe Zahl ist die `sequence` der Events.

Ablauf in ändernden Calls (Dokumente, Transitions):
1. API-Key prüfen, sonst 401.
2. Request laden, gefiltert nach Corporation, sonst 404.
3. `If-Match` fehlt oder ist `*`: 428.
4. `If-Match` weicht von der geladenen Version ab: 412.
5. Body validieren, sonst 400.
6. State Machine prüft den Übergang, sonst 409.
7. Speichern mit `WHERE Id = @id AND Version = @expected`. Trifft das Update 0 Zeilen (paralleler Gewinner), wirft EF `DbUpdateConcurrencyException`, Antwort 412.

Schritt 7 garantiert, dass von zwei parallelen Calls auf derselben Version genau einer gewinnt; Schritt 4 ist die frühe Prüfung.

**Verworfen:**
- SQL-Server-`rowversion`: automatisch gepflegt, aber datenbankweit und als Event-Sequence für Empfänger schwer lesbar.
- `If-Match: *` akzeptieren: würde den Schutz vor verlorenen Updates aushebeln.

## ADR-007: Mandanten, Validierung und Fehlerformat

**Mandanten**
- Middleware liest `X-Api-Key`, bildet SHA-256 und sucht den Hash in `ApiKeys`; Treffer setzt einen scoped `TenantContext`, sonst 401. Gespeichert wird nur der Hash. Mehrere Keys pro Corporation erlauben Rotation ohne Ausfall.
- EF Global Query Filter auf `CorporationId` für `AssessmentRequests`, `AuditEntries`, `OutboxEvents`. Fremde IDs finden nichts und ergeben 404. Der Outbox-Worker läuft ohne Tenant und schaltet den Filter gezielt mit `IgnoreQueryFilters()` ab.

**Validierung**
- Body wird als `JsonDocument` gelesen und feldweise geprüft (Typ, Pflicht, Regel). Alle Fehler werden gesammelt; kaputtes JSON ergibt einen Fehler auf Feld `$`. Kein Model Binding in ein DTO, da es beim ersten Typfehler abbricht und ein anderes Format liefert.
- Zeitabhängige Regeln nutzen den injizierten `TimeProvider`.

**Fehlerformat:** RFC 9457 Problem Details mit `errorCode` und `correlationId`; bei 400 zusätzlich `errors` als Liste von `{ field, code, message }`.

**Verworfen:**
- Explizites `Where` je Handler: ein vergessener Filter wäre ein Datenleck.
- `ValidationProblemDetails` (`errors` als Dictionary von Meldungen): keine maschinenlesbaren Codes pro Feld.

## ADR-008: Plattform

**Entscheidung:** .NET 10 LTS mit EF Core 10 und SQL Server 2022. .NET 8 ist seit 10.11.2026 ohne Support; die Aufgabe erlaubt ".NET 8 or later".

## Vorschlag: Codes und Namen (final im README)

- `routingReason`: `Emergency`, `ThresholdExceeded`, `AlwaysExpertDamageType`, `RequiredDocumentsPresent`, `DocumentsMissing`, `DocumentsCompleted`
- Audit-Trigger: `Created`, `DocumentsAdded`, `Start`, `Complete`, `Cancel`
- Error-Codes: `validation_failed`, `unauthorized`, `not_found`, `idempotency_conflict`, `invalid_transition`, `precondition_required`, `precondition_failed`, `invalid_cursor`
- Feld-Codes (Auswahl, in `errors[].code`): `required`, `invalid_type`, `invalid_value`, `too_long`, `currency_mismatch`, `country_not_configured`, `amount_not_positive`, `too_many_decimals`, `date_in_future`, `date_too_old`, `too_many_documents`, `documents_empty`

## ADR-009: Reiches Domänenmodell

**Entscheidung:** `AssessmentRequest` hat Properties mit `private set` und ändert sich nur über eigene Methoden (`Create`, `AddDocuments`, `Apply`). Jede Methode prüft die Lifecycle-Regel, setzt Status, Route, `Version` und `UpdatedAtUtc` und gibt eine `StateChange` zurück.

- Lifecycle-Regeln stehen an einer Stelle und sind ohne Datenbank testbar.
- `Version++` kann kein Handler vergessen; der ETag-Schutz hängt nicht an Disziplin.
- Handler beschreiben nur den Ablauf: laden, prüfen, ändern, speichern.

**Verworfen:** Anämisches Modell mit öffentlichen Settern und Logik in den Handlern: Regeln verteilt und doppelt, vergessene Versionserhöhung bleibt unbemerkt.

## ADR-010: Routing als if-Kette

**Entscheidung:** `RoutingEngine.Decide` prüft die fünf Regeln als if-Kette in der vorgegebenen Reihenfolge; die erste passende gewinnt.

- Bei fünf einzeiligen Regeln ist die Reihenfolge auf einen Blick lesbar; eine neue Regel ist eine Zeile plus Test.
- Tests laufen über `Decide` mit allen Fällen.

**Verworfen:** Eine Klasse pro Regel (`IRoutingRule`): mehr Struktur als Inhalt. Sinnvoll erst, wenn Regeln eigene Abhängigkeiten, Konfiguration oder pro Corporation unterschiedliche Reihenfolgen bekommen.

## ADR-011: ChangeRecorder für Audit und Outbox

**Entscheidung:** Handler rufen nach jeder Änderung explizit `ChangeRecorder.Record(request, change, now)` auf. Er legt den `AuditEntry` an und, bei Anlage oder Statuswechsel, das `OutboxEvent` (Status `NotApplicable` ohne Webhook-URL). Gespeichert wird beides im selben `SaveChangesAsync` wie die Änderung.

- Im Request-Durchlauf sichtbar: man sieht im Handler, woher Audit und Event kommen.
- Ein vergessener Aufruf wird durch Integrationstests aufgedeckt, die für jeden ändernden Endpunkt den Audit-Eintrag prüfen.

**Verworfen:** Automatische Erzeugung in einem überschriebenen `SaveChangesAsync` aus gesammelten Änderungen: nicht vergessbar, aber unsichtbar im Ablauf und schwerer zu erklären.

## ADR-012: Dokumente nachreichen und fehlende Dokumente

**Entscheidung 1:** `POST /api/assessment-requests/{id}/documents` mit leerer Liste (`{ "documents": [] }`) wird mit 400 abgelehnt, Feld-Code `documents_empty`. Die Aufgabe lässt den Fall offen; ein Aufruf ohne Dokumente ändert nichts, würde aber eine neue Version und einen Audit-Eintrag erzeugen. Beim Intake bleibt eine leere oder fehlende Liste erlaubt (Default leer).

**Entscheidung 2:** `missingDocuments` wird nicht gespeichert, sondern berechnet, und ist nur bei Route `ManualReview` gefüllt:

```csharp
public IReadOnlyList<MissingDocument> MissingDocuments =>
    Route == Route.ManualReview ? DocumentRequirements.Missing(Documents) : [];
```

Ein Request mit Route `ExpertReview` ohne Foto liefert damit `missingDocuments: []`, wie die Aufgabe verlangt. Dokumente nachreichen ist in `AwaitingDocuments`, `Open` und `InReview` erlaubt, unabhängig von der Route; in `Completed` und `Cancelled` gibt es 409.

**Prüfreihenfolge am Endpunkt:** 401, 404, 428, 412, 400 (`DocumentsRequestValidator`: JSON, Einträge, leere Liste, Gesamtzahl höchstens 20), 409 (`LifecycleStateMachine.CanAddDocuments`).
