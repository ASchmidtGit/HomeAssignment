# Klassendiagramme

Stand: 2026-12-14. Drei Sichten: das Domänenmodell (was gespeichert wird), die Domänenlogik
(reines C#, ohne EF und HTTP) und die Infrastruktur mit den Features (wie ein Request durchläuft).
Entscheidungen dazu: [decisions.md](decisions.md).

## 1. Domänenmodell

`AssessmentRequest` ist das zentrale Aggregat. Es hält die unveränderlichen Originaldaten
(`IntakeSubmission`, für die Idempotenz), den aktuellen Zustand und die `Version` (ETag und Event-Sequence).
Jede Änderung liefert eine `StateChange` zurück, aus der der Handler den Audit-Eintrag und das Outbox-Event erzeugt.

```mermaid
classDiagram
    direction LR

    class Corporation {
        +Guid Id
        +string Name
        +string? WebhookUrl
    }
    class ApiKey {
        +Guid Id
        +Guid CorporationId
        +string KeyHash
        +DateTimeOffset CreatedAtUtc
        +DateTimeOffset? RevokedAtUtc
    }
    class Country {
        +string Code
        +string Currency
        +decimal DefaultExpertThreshold
    }
    class CorporationCountry {
        +Guid CorporationId
        +string CountryCode
        +decimal? ExpertThresholdOverride
    }
    class CorporationExpertDamageType {
        +Guid CorporationId
        +DamageType DamageType
    }

    class AssessmentRequest {
        +long Seq
        +Guid Id
        +Guid CorporationId
        +string ExternalOrderId
        +IntakeSubmission Submission
        +string Fingerprint
        +RequestStatus Status
        +Route Route
        +RoutingReason RoutingReason
        +List~DocumentType~ Documents
        +int Version
        +DateTimeOffset CreatedAtUtc
        +DateTimeOffset UpdatedAtUtc
        +IReadOnlyList~MissingDocument~ MissingDocuments
        +Create(corporationId, submission, decision, now)$ AssessmentRequest
        +AddDocuments(documents, now) StateChange
        +Apply(action, now) StateChange
    }
    class IntakeSubmission {
        <<value object>>
        +string ExternalOrderId
        +string CountryCode
        +string Currency
        +decimal EstimatedDamageAmount
        +DamageType DamageType
        +DateOnly IncidentDate
        +bool IsEmergency
        +IReadOnlyList~DocumentType~ Documents
        +ComputeFingerprint() string
        +DifferingFields(other) IReadOnlyList~string~
    }
    class StateChange {
        <<value object>>
        +LifecycleTrigger Trigger
        +RequestStatus? StatusBefore
        +RequestStatus StatusAfter
        +Route? RouteBefore
        +Route RouteAfter
        +bool StatusChanged
    }
    class AuditEntry {
        +long Id
        +Guid RequestId
        +Guid CorporationId
        +DateTimeOffset AtUtc
        +LifecycleTrigger Trigger
        +RequestStatus? StatusBefore
        +RequestStatus StatusAfter
        +Route? RouteBefore
        +Route RouteAfter
    }
    class OutboxEvent {
        +Guid Id
        +Guid CorporationId
        +Guid RequestId
        +EventType Type
        +int Sequence
        +DateTimeOffset OccurredAtUtc
        +string Payload
        +OutboxStatus Status
        +int Attempts
        +DateTimeOffset NextAttemptAtUtc
        +DateTimeOffset? LockedUntilUtc
        +string? LastError
    }

    Corporation "1" --> "*" ApiKey
    Corporation "1" --> "*" CorporationCountry
    Country "1" --> "*" CorporationCountry
    Corporation "1" --> "*" CorporationExpertDamageType
    Corporation "1" --> "*" AssessmentRequest
    AssessmentRequest *-- "1" IntakeSubmission : Originaldaten, unveränderlich
    AssessmentRequest "1" --> "*" AuditEntry : append-only
    AssessmentRequest "1" --> "*" OutboxEvent
    AssessmentRequest ..> StateChange : erzeugt
```

```mermaid
classDiagram
    direction LR
    class DamageType {
        <<enumeration>>
        Water
        Fire
        Storm
        Glass
        Other
    }
    class DocumentType {
        <<enumeration>>
        Invoice
        CostEstimate
        DamagePhoto
        Other
    }
    class Route {
        <<enumeration>>
        ExpertReview
        AutomaticReview
        ManualReview
    }
    class RequestStatus {
        <<enumeration>>
        AwaitingDocuments
        Open
        InReview
        Completed
        Cancelled
    }
    class RoutingReason {
        <<enumeration>>
        Emergency
        ThresholdExceeded
        AlwaysExpertDamageType
        RequiredDocumentsPresent
        DocumentsMissing
        DocumentsCompleted
    }
    class MissingDocument {
        <<enumeration>>
        DamagePhoto
        InvoiceOrCostEstimate
    }
    class LifecycleTrigger {
        <<enumeration>>
        Created
        DocumentsAdded
        Start
        Complete
        Cancel
    }
    class TransitionAction {
        <<enumeration>>
        Start
        Complete
        Cancel
    }
    class EventType {
        <<enumeration>>
        RequestCreated
        StatusChanged
    }
    class OutboxStatus {
        <<enumeration>>
        Pending
        Delivered
        Failed
        NotApplicable
    }
```

## 2. Domänenlogik

Reines C# im Ordner `Domain/`, ohne Datenbank testbar. Die Konfiguration aus der DB kommt als
`CorporationSettings` herein; Validierung und Routing kennen keine Tabellen.

```mermaid
classDiagram
    direction TB

    class CorporationSettings {
        <<read model>>
        +Guid CorporationId
        +string? WebhookUrl
        +IReadOnlyDictionary~string, CountrySettings~ Countries
        +IReadOnlySet~DamageType~ AlwaysExpertDamageTypes
        +RoutingPolicyFor(countryCode) RoutingPolicy
    }
    class CountrySettings {
        <<value object>>
        +string Code
        +string Currency
        +decimal ExpertThreshold
    }
    class RoutingPolicy {
        <<value object>>
        +decimal ExpertThreshold
        +IReadOnlySet~DamageType~ AlwaysExpertDamageTypes
    }

    class RoutingEngine {
        -IReadOnlyList~IRoutingRule~ rules
        +Decide(submission, policy) RoutingDecision
    }
    class IRoutingRule {
        <<interface>>
        +TryDecide(submission, policy) RoutingDecision?
    }
    class EmergencyRule
    class ThresholdRule
    class AlwaysExpertDamageTypeRule
    class RequiredDocumentsRule
    class ManualReviewFallbackRule
    class RoutingDecision {
        <<value object>>
        +Route Route
        +RoutingReason Reason
        +IReadOnlyList~MissingDocument~ MissingDocuments
    }
    class DocumentRequirements {
        <<static>>
        +Missing(documents)$ IReadOnlyList~MissingDocument~
    }

    class LifecycleStateMachine {
        <<static>>
        -Dictionary transitions
        +TryApply(status, action, out next)$ bool
        +CanAddDocuments(status)$ bool
    }

    class IntakeRequestValidator {
        +Validate(JsonElement body, CorporationSettings settings, DateOnly todayUtc) ValidationResult~IntakeSubmission~
    }
    class DocumentsRequestValidator {
        +Validate(JsonElement body, int currentCount) ValidationResult~IReadOnlyList~DocumentType~~
    }
    class TransitionRequestValidator {
        +Validate(JsonElement body) ValidationResult~TransitionAction~
    }
    class ValidationResult~T~ {
        +T? Value
        +IReadOnlyList~FieldError~ Errors
        +bool IsValid
    }
    class FieldError {
        <<value object>>
        +string Field
        +string Code
        +string Message
    }

    CorporationSettings "1" *-- "*" CountrySettings
    CorporationSettings ..> RoutingPolicy : erzeugt
    RoutingEngine o-- "5, geordnet" IRoutingRule
    IRoutingRule <|.. EmergencyRule : 1
    IRoutingRule <|.. ThresholdRule : 2
    IRoutingRule <|.. AlwaysExpertDamageTypeRule : 3
    IRoutingRule <|.. RequiredDocumentsRule : 4
    IRoutingRule <|.. ManualReviewFallbackRule : 5
    RoutingEngine ..> RoutingDecision
    RequiredDocumentsRule ..> DocumentRequirements
    ManualReviewFallbackRule ..> DocumentRequirements
    IntakeRequestValidator ..> CorporationSettings
    IntakeRequestValidator ..> ValidationResult~T~
    ValidationResult~T~ *-- FieldError
```

Die Reihenfolge der Regeln ist die Reihenfolge in der Liste; die erste Regel mit Ergebnis gewinnt.
Eine neue Regel im Interview ist eine neue Klasse plus ein Eintrag an der richtigen Stelle.

## 3. Infrastruktur und Features

Ein Request läuft: `CorrelationIdMiddleware` → `ApiKeyMiddleware` (setzt `TenantContext`) → Endpunkt →
Handler. Der Handler lädt mit dem `IntakeDbContext` (Global Query Filter auf den Mandanten), ruft die
Domänenlogik und speichert Request, `AuditEntry` und `OutboxEvent` in einer Transaktion.

```mermaid
classDiagram
    direction TB

    class TenantContext {
        +Guid CorporationId
        +bool IsResolved
    }
    class ApiKeyMiddleware {
        +InvokeAsync(HttpContext, IntakeDbContext, TenantContext) Task
    }
    class IntakeDbContext {
        +DbSet~AssessmentRequest~ AssessmentRequests
        +DbSet~AuditEntry~ AuditEntries
        +DbSet~OutboxEvent~ OutboxEvents
        +DbSet~Corporation~ Corporations
        +DbSet~ApiKey~ ApiKeys
        +DbSet~Country~ Countries
        -Guid tenantId
    }
    class CorporationSettingsProvider {
        +GetAsync(corporationId) Task~CorporationSettings~
    }
    class ChangeRecorder {
        +Record(request, change, now) void
    }

    class SubmitIntakeHandler {
        +HandleAsync(JsonElement body) Task~IResult~
    }
    class AddDocumentsHandler {
        +HandleAsync(Guid id, string? ifMatch, JsonElement body) Task~IResult~
    }
    class ApplyTransitionHandler {
        +HandleAsync(Guid id, string? ifMatch, JsonElement body) Task~IResult~
    }
    class GetRequestHandler {
        +HandleAsync(Guid id) Task~IResult~
    }
    class ListRequestsHandler {
        +HandleAsync(ListQuery query) Task~IResult~
    }
    class GetHistoryHandler {
        +HandleAsync(Guid id) Task~IResult~
    }

    class ETag {
        <<static>>
        +From(version)$ string
        +TryParse(ifMatch, out version)$ bool
    }
    class PageCursor {
        <<value object>>
        +DateTimeOffset CreatedAtUtc
        +long Seq
        +string FilterHash
        +Encode() string
        +TryDecode(value, out cursor)$ bool
    }
    class Problems {
        <<static>>
        +Validation(errors)$ IResult
        +NotFound()$ IResult
        +IdempotencyConflict(externalOrderId, fields)$ IResult
        +InvalidTransition(status, trigger)$ IResult
        +PreconditionRequired()$ IResult
        +PreconditionFailed()$ IResult
    }
    class AssessmentRequestResponse {
        <<dto>>
    }

    class OutboxWorker {
        <<BackgroundService>>
        #ExecuteAsync(stoppingToken) Task
    }
    class OutboxStore {
        +ClaimBatchAsync(perCorporationLimit, lease) Task~IReadOnlyList~OutboxEvent~~
        +MarkDeliveredAsync(id) Task
        +MarkFailedAttemptAsync(id, error, nextAttemptAt) Task
    }
    class WebhookSender {
        -HttpClient http
        +SendAsync(url, event) Task~DeliveryResult~
    }
    class RetrySchedule {
        <<static>>
        +MaxAttempts = 5
        +NextAttemptAt(attempts, now)$ DateTimeOffset?
    }

    ApiKeyMiddleware ..> TenantContext : setzt
    IntakeDbContext ..> TenantContext : Global Query Filter
    SubmitIntakeHandler ..> CorporationSettingsProvider
    SubmitIntakeHandler ..> IntakeDbContext
    SubmitIntakeHandler ..> ChangeRecorder
    AddDocumentsHandler ..> ChangeRecorder
    ApplyTransitionHandler ..> ChangeRecorder
    AddDocumentsHandler ..> ETag
    ApplyTransitionHandler ..> ETag
    ListRequestsHandler ..> PageCursor
    SubmitIntakeHandler ..> Problems
    GetRequestHandler ..> AssessmentRequestResponse
    ChangeRecorder ..> IntakeDbContext : AuditEntry + OutboxEvent
    OutboxWorker ..> OutboxStore
    OutboxWorker ..> WebhookSender
    OutboxWorker ..> RetrySchedule
    OutboxStore ..> IntakeDbContext : IgnoreQueryFilters
```

`ChangeRecorder` ist die eine Stelle, die aus einer `StateChange` den Audit-Eintrag und, bei
Statuswechsel oder Anlage, das Outbox-Event macht. So kann kein Handler das eine ohne das andere schreiben.
