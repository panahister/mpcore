# ADR-021 — Audit records that can be collected into one audit log

- Status: Proposed, 2026-12-29. Accepting it is for the repository owner
- Date: 2026-12-29
- Extends: ADR-007 (the actor of an audit record), ADR-011 (what a handler may depend on), ADR-020 (compatibility)

## Context

Business audit writes each service's records into that service's own database. A product of several services wants
one audit log for the whole product. The packages that collect the records, MP Audit, live outside MP Core. They can
collect only what a record carries, and a record of MP Core 1.0 lacks five things:

1. an identity, so that a record delivered twice is stored once;
2. a scope: a record with no tenant may be a platform event or a mistake, and nothing tells them apart;
3. a retention class and the product's access dimensions, which decide how long it is kept and who may read it;
4. the version of the changed entity, without which records from several places cannot be put in order;
5. any trace of a record that was lost. A best-effort entity whose capture fails leaves a log line, and in the audit
   data the change does not exist.

The fifth has a second half: when the audit row of a best-effort entity could be built and not written, the save failed
with it, because the row was in the same batch as the change. "Best effort" protected the change only from a failure to
build the record.

## Decision

### 1. All of it is opt-in, in two calls that go together

Records are completed by `CompletingAuditSink`, which has one constructor. The code Wolverine generates for a handler
does not choose between constructors as the container does, and once chose the one that left the record incomplete.

`AddMPCoreAudit(policy, capture => ...)` takes `AuditCaptureOptions`, and `ApplyMPCoreAudit(AuditTableShape.Collected)`
maps the columns. A host that calls neither keeps its behaviour and its table, and needs no migration (ADR-020). A host
that does one without the other is refused at its first audited save, because fields would be lost in silence.

### 2. A record is complete, or it is refused

Every record gets an event id, a scope, a retention class and access attributes. A record with no tenant takes
`DefaultTenantId`; without one it is refused, unless the code runs inside `AuditPlatformScope.Enter()`. A missing tenant
therefore never passes for a platform event. Rows older than the migration keep a null scope, "not known".

### 3. Fail-open leaves a gap, in the same transaction

The records of a fail-open entity are written after the business rows, on the same connection and transaction, each
behind a savepoint. One that cannot be built or written is replaced by a record of category `CaptureGap`: which record,
what happened, by whom, when, and the kind of failure. It carries no value, and not the message of the failure, which may
quote one. `mpcore.audit.capture_gaps` counts them; `recorded=false` means that the gap record was lost as well.

A fail-open entity is named twice, in the audit list and in `FailOpenAllowed`, by whoever approves it. If the two differ,
or the entity is in `AlwaysClosed`, the host does not start. A platform event is always fail-closed.

Where no savepoint can be set, under `TransactionScope` or a retrying execution strategy without a transaction, a
fail-open record is written with its change and fails with it. Nor does a savepoint help when Npgsql closes the
connection, as it does on SQLSTATE class 53 (a full disk): the change fails. Fail-open protects against a bad audit
record, not against a database that is down. After such a failure, or a lost connection at the commit, the change tracker
may already count the change as saved: run the whole operation again on a new context, and do not call save again.

A save that fails takes back the records capture added to it, so saving again after a conflict records the change once.
What a handler recorded itself stays queued, because it is recorded once.

### 4. The entity carries its version

`IVersionedEntity` (`MPCore.Domain`) is raised by `MPCoreDbContext` on every save that changes the entity, deletion
included. It is computed from the stored version, so a save that failed and is tried again leaves no hole. A product may
map it as its concurrency token; then two writers cannot take the same number.

### 5. Reads are audited by an explicit call

`IAuditReadRecorder` commits its record before it returns, and its failure reaches the caller, so a handler that awaits
it first returns no data without a record. A long read, such as an export, has a start and an outcome with one attempt id.

### 6. Checks a product may switch on

| Check | What it prevents |
|---|---|
| `AuditPolicy.Actions(...)`: only these action names are accepted | a misspelled action that no search finds |
| `NotAudited(...)` and `AuditCoverage.FindUndecided(model, policy)`, for a test of the product | a new column nobody decided on |
| `AuditPolicy.MaskByWholeWords(...)` | `CompanyName` masked for `pan`, `ShippingAddress` refused for `pin` |

Whole-word matching is a choice and not the default: it stops recognising a name written as one word, such as
`Homephone`, and a mask that disappears with an update of a package would be a leak.

### 7. A record knows whether it was sent

A record reaches the audit log of the product only after it is committed, so something must find the committed records
and send them. MP Core provides the two parts that need its table, and sends nothing itself: a column `SentAtUtc`, and
`IAuditUnsentRecords`, which takes a batch of unsent records, lets the caller store its messages in the same transaction
and marks the records. A message and its mark commit together or not at all.

Replicas take different records (`FOR UPDATE SKIP LOCKED`). A partial index holds the unsent records only, so looking for
them does not slow down as the table grows. Records from before the migration have no scope and are never taken.

## Alternatives that were not taken

| Alternative | Why not |
|---|---|
| Add the columns for everyone in 1.1.0 | Every product with audit would need a migration to take a minor version |
| Write fail-open records on a connection of their own | The record could commit while the change rolls back, and the reverse |
| Write the gap after the transaction | A crash between the two loses the gap, and the change is then missing with no sign of it |
| Treat a missing tenant as the platform | The mistake that most needs to be seen would look correct |
| Send a record while it is saved | A save rolled back outside a message handler still sent its event, and two more cases failed (spike 1 of MP Audit) |
| Put collection, storage and search into MP Core | They are a capability of their own, with their own database and release rhythm |

## Consequences

- `BestEffort()` is obsolete and means `FailurePolicy(AuditFailurePolicy.FailOpen)`. It is removed no earlier than 2.0.
- A fail-open entity costs one extra statement and two savepoint commands for each record.
- A bulk statement (`ExecuteUpdate`, raw SQL) passes the interceptor by, as before. Nothing here records it.
- Not decided here: the hash and encoding of a record and a digest of stored records, which belong to the contract of
  MP Audit; a limit on the size of the audit table. The hash is computed when a record is sent, so MP Core does not
  depend on that contract. An edit of a stored record before it is sent is therefore not detected.

## Sources

PostgreSQL 17 documentation, *SAVEPOINT*, *SELECT* (`SKIP LOCKED`), *Partial
Indexes* and *Appendix A, PostgreSQL Error Codes* (class 53, insufficient resources).
Microsoft Learn, *EF Core: Using transactions* (savepoints) and *Connection resiliency* (execution strategies and
transactions). The guarantees in sections 3 and 7 are held by `CollectedAuditTests`, against PostgreSQL.
