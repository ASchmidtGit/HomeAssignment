# Request-Durchlauf: Transition "Start"

Ein ändernder Request von HTTP bis zur Datenbank, inklusive aller Abbruchpunkte in der vorgegebenen
Reihenfolge (401, 404, 428, 412, 400, 409) und der späteren Webhook-Zustellung.
Klassen: [class-diagrams.md](class-diagrams.md), Bild 4.

```mermaid
sequenceDiagram
    autonumber
    actor Client as Versicherer (Client)
    participant Corr as CorrelationIdMiddleware
    participant Auth as ApiKeyMiddleware
    participant H as ApplyTransitionHandler
    participant Db as IntakeDbContext
    participant V as TransitionRequestValidator
    participant R as AssessmentRequest
    participant SM as LifecycleStateMachine
    participant Rec as ChangeRecorder
    participant SQL as SQL Server

    Client->>Corr: POST /api/assessment-requests/{id}/transitions<br/>X-Api-Key, If-Match: "3", { "action": "Start" }
    Corr->>Auth: Correlation-ID gesetzt (Header oder neu)
    Auth->>SQL: ApiKeys: Hash suchen
    alt Key fehlt oder unbekannt
        Auth-->>Client: 401 unauthorized
    end
    Auth->>H: TenantContext.CorporationId gesetzt

    H->>Db: Request laden (Global Query Filter auf Corporation)
    Db->>SQL: SELECT ... WHERE Id = @id AND CorporationId = @tenant
    alt nicht gefunden oder fremde Corporation
        H-->>Client: 404 not_found
    end

    alt If-Match fehlt oder "*"
        H-->>Client: 428 precondition_required
    else If-Match passt nicht zu Version
        H-->>Client: 412 precondition_failed
    end

    H->>V: Body prüfen
    alt Body ungültig
        V-->>H: FieldErrors
        H-->>Client: 400 validation_failed
    end
    V-->>H: TransitionAction.Start

    H->>R: Apply(Start, now)
    R->>SM: TryApply(Open, Start)
    alt Übergang nicht erlaubt
        SM-->>R: false
        R-->>H: InvalidTransitionException
        H-->>Client: 409 invalid_transition
    end
    SM-->>R: true, InReview
    R-->>H: StateChange(Start, Open → InReview), Version 3 → 4

    H->>Rec: Record(request, change, now)
    Rec->>Db: AuditEntry hinzufügen
    Rec->>Db: OutboxEvent hinzufügen (Pending, Sequence 4)

    H->>Db: SaveChangesAsync()
    Db->>SQL: BEGIN TRAN<br/>UPDATE ... WHERE Id = @id AND Version = 3<br/>INSERT AuditEntries, INSERT OutboxEvents<br/>COMMIT
    alt 0 Zeilen aktualisiert (paralleler Gewinner)
        Db-->>H: DbUpdateConcurrencyException
        H-->>Client: 412 precondition_failed
    end
    H-->>Client: 200 OK, ETag: "4", AssessmentRequestResponse

    Note over SQL: Zustellung unabhängig vom HTTP-Request

    participant W as OutboxWorker
    participant Hook as Webhook des Versicherers
    loop alle 1 bis 2 Sekunden
        W->>SQL: ClaimBatch (UPDLOCK, READPAST, max k je Corporation, Lease setzen)
        SQL-->>W: OutboxEvent
        W->>Hook: POST { eventId, requestId, type, sequence, occurredAtUtc }
        alt 2xx
            W->>SQL: Status Delivered
        else Fehler oder Timeout (5 s)
            W->>SQL: Attempts + 1, NextAttemptAtUtc (Backoff), nach 5 Versuchen Failed
        end
    end
```
