# 0022. Publish integration events through a transactional outbox, with our own relay

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

Phase 4 lets modules learn what happened elsewhere without calling each other: a customer is told that money arrived, an audit trail records who did what. The module where something happened announces it; it does not know who listens.

The announcement goes to a message broker (RabbitMQ, [ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)), and the change it announces goes to PostgreSQL. There is no transaction across the two (the **dual write** problem):

| Order | If the process dies in between |
|---|---|
| Commit, then publish | The transfer is done and the event is lost: no notification, no audit record. |
| Publish, then commit | The event is out and the commit fails: the customer is told about money that never moved. |

This is the problem of [ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md) and [ADR 0014](0014-synchronous-transfers-and-recovery.md) again: two stores, no atomic write across them.

A library could do this for us. MassTransit is the most common choice in .NET, but its version 9 needs a paid licence and the free version 8 is supported until the end of 2026. Wolverine (MIT core) brings its own handler model, which would compete with MediatR ([ADR 0015](0015-use-mediatr.md)).

## Decision

- **Each module writes its events to its own outbox table**, in its own schema (`ledger.outbox`, `transfers.outbox`, `identity.outbox`), through its own `DbContext`, **in the same `SaveChanges` as the change** they announce. The transaction either stores both or neither. A module never writes to another module's schema.
- **A row** is `id` (UUIDv7, also the message id), `type`, `payload` (jsonb), `occurred_at` (set by the database, the start of the transaction) and `published_at` (null while waiting). A partial index covers only the waiting rows: on 2 million rows the relay's query takes 0.3 ms instead of 483 ms, with an index of 16 kB instead of 60 MB.
- **Event types are stable names with a version**, such as `transfers.transfer_completed.v1`, never CLR type names. The payloads are records of primitives in each module's `Contracts` project ([ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md)). A breaking change is a new version (`.v2`), published next to the old one for a while.
- **Our own code, in a new building block `Banking.Messaging`**, with the official `RabbitMQ.Client` only. Modules call `modelBuilder.AddOutbox()` and `services.AddOutboxRelay<TContext>()`.
- **A relay per module**, a `BackgroundService` like the recovery job ([ADR 0014](0014-synchronous-transfers-and-recovery.md)):
  - Every second it takes up to 100 waiting rows, oldest first, with `FOR UPDATE SKIP LOCKED`. A second instance of the application takes other rows instead of waiting.
  - It publishes each row with **publisher confirms** and sets `published_at` only once the broker has confirmed it. A full batch is followed by another round at once.
  - If the broker refuses a message or is unreachable, the round stops there. It commits what the broker had already confirmed, so those are not sent twice, and leaves the rest waiting.
  - The relay keeps one channel open across rounds and replaces it once the broker has closed it.
- **Delivery is at least once.** A relay that dies after the confirm and before its commit publishes the message again on its next round. Consumers recognise the second copy ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)).
- **Order is not guaranteed** across rounds, relays or instances. Consumers do not rely on it.

## Alternatives considered

- **MassTransit or Wolverine:** less code, with retries, dead lettering and sagas included. Rejected for this project: the outbox is the point of the phase, and we want to be able to explain every line of it. MassTransit 8's support ends in 2026, version 9 is paid, and Wolverine would take over MediatR's job. A team building a product would likely choose one of them; this decision would be revisited if sagas or many more consumers arrived.
- **CAP (DotNetCore.CAP):** an MIT outbox library with a smaller community.
- **One shared outbox table:** every module would write into a schema it does not own.
- **`LISTEN/NOTIFY` to wake the relay at once:** lower latency, but notifications can be lost, so polling would still be needed. It can be added later.
- **Change data capture** (logical replication, Debezium): the relay disappears, the database's change stream is read instead. The right answer at scale, but it needs Kafka Connect or similar infrastructure.

## Consequences

- A committed change is always announced, sooner or later. A rolled-back change is never announced. Requests do not depend on the broker: while it is down, transfers still succeed and their events wait (a test stops the broker and checks this).
- Every consumer must be idempotent.
- Events arrive with a delay: one relay interval at most when everything is healthy, longer while the broker is down.
- **Known limitations:**
  - **A message the broker always refuses blocks its relay.** Every round stops at it, and the messages behind it are never published. There is no attempt counter to set it aside yet. *Closed in phase 5:* a refused message waits, and is set aside after 5 attempts ([ADR 0035](0035-set-aside-what-keeps-failing.md)).
  - **Confirms are awaited one message at a time.** At high volume confirms would be awaited in batches.
  - **Published rows are never deleted** (phase 5, with the other cleanup jobs). *Closed in phase 5:* after 7 days ([ADR 0034](0034-retention-each-module-removes-its-own-rows.md)).
  - **No health check for the broker:** `/health` does not look at RabbitMQ (phase 5). *Closed in phase 5:* readiness reports it as degraded ([ADR 0028](0028-health-liveness-and-readiness.md)).
  - The relay's loop itself is not tested: tests call `RunOnceAsync`, as for the recovery job.
