# ADR-022 — A limit for audit records that wait to be sent

- Status: Proposed, 2026-12-30. Accepting it is for the repository owner
- Date: 2026-12-30
- Extends: ADR-021 (audit records that can be collected), which left a limit on the audit table undecided

## Context

With ADR-021 a relay outside MP Core sends the committed records of a service to the audit log of its product. While the
broker or the relay is down, the records wait in the service's own database. Nothing stops them from filling its disk.
PostgreSQL then refuses every write, and fail-open does not help: Npgsql closes the connection on SQLSTATE class 53, so
the savepoint is lost with the transaction (ADR-021, section 3).

So the service has to stop recording before the disk is full. Only the relay knows how much is waiting. Only capture
knows which change needs its record and which may go on with a gap.

## Decision

### 1. MP Core asks, and does not measure

`IAuditCapacity` has one member, `Current`. Whoever sends the records registers it as a singleton. Capture asks it for
each record of a host that uses `AuditCaptureOptions`. Without a registration there is always room, and nothing changes.

| `AuditCapacity` | A change, action, attempt or read that needs its record | A change of a fail-open entity |
|---|---|---|
| `Available` | is recorded | is recorded |
| `GapRecordsOnly` | is refused with `AuditCapacityExceededException`, and nothing of it is stored | proceeds and leaves a gap record |
| `Exhausted` | is refused in the same way | proceeds; its gap is only counted (`mpcore.audit.capture_gaps`, `recorded=false`) |

### 2. The refusal comes before the save

It is an exception in the process and not an error of the database. No transaction is broken by it, the same save works
as soon as there is room, and a gap record needs no savepoint for this reason. The exception has a type of its own, so
that a host can answer "temporarily unavailable" and a message handler can try again later.

### 3. What the implementation must keep to

`Current` is asked on the path of every save. It answers from memory and does not throw. It may be some seconds old, so
the limit is approximate, and the disk needs room beyond it.

## Alternatives that were not taken

| Alternative | Why not |
|---|---|
| A trigger that refuses the insert | Every product would need it in a migration, and it would have to count: exactly, which makes all saves wait for one row, or roughly, which is what this does without a trigger |
| A limit on the physical size of the table | The file does not shrink when records are deleted. A limit reached once would stay reached with the backlog long gone |
| Measuring in MP Core | MP Core does not send, so it cannot know what waits in the outbox of the relay |
| Fail-open for everything once the limit is reached | A long outage would switch off the audit of the changes that need it most |

## Consequences

- A product that registers a limit chooses that some of its business stops in a long outage of the audit path, before
  all of it stops with a full disk.
- Several replicas may see the limit some seconds apart.
- A write that passes capture by, such as raw SQL into the audit table, is not limited.
- The change touches two packages, the port and the provider that asks it, as every port of ADR-021 does.

## Sources

PostgreSQL 17 documentation, *Routine Vacuuming* (space of deleted rows is kept for reuse) and *Appendix A* (class 53).
The guarantees in sections 1 and 2 are held by `CollectedAuditTests`, against PostgreSQL, and were seen failing.
