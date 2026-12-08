# 0034. Retention: each module removes its own rows, in batches

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

Some tables grow every day while nobody reads their old rows:

- published outbox rows ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md));
- handled inbox rows ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md));
- completed Idempotency-Keys ([ADR 0012](0012-idempotency.md));
- ended sessions with their refresh tokens ([ADR 0018](0018-access-and-refresh-tokens.md)).

Unremoved, they slow their indexes and grow every backup. Separately, a key whose request died with its process stayed "in progress", and every retry with it got 409, for ever (ADR 0012).

## Decision

- **Retention periods** (`Cleanup` settings):

  | Table | Removed | After |
  |---|---|---|
  | `*.outbox` | published rows; a waiting row never | 7 days |
  | `*.inbox` | handled messages | 30 days |
  | `idempotency.requests` | completed keys | 24 hours |
  | `idempotency.requests` | keys whose request never finished | 10 minutes |
  | `identity.sessions` | sessions ended by revocation or by their absolute lifetime, with their refresh tokens (cascade) | 30 days |
  | dead letter queues | messages nobody sent back (queue message TTL) | 14 days |

  `audit.records` ([ADR 0026](0026-audit-log-fed-by-events.md)), notifications and reconciliation results are never removed.
- **Each module cleans its own tables** ([ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md)).
  - A module registers an `ICleanupJob` (SharedKernel) for each of its tables: a name, and "remove at most N rows that expired before this moment".
  - Outbox and inbox jobs are generic in `Banking.Messaging`. Registering a relay or a consumer registers its cleanup too, and the table name comes from the context's model.
  - The runner in `Banking.Web` knows no table. It runs every registered job every hour, and one failing table does not stop the others.
- **Rows go in batches of 1000, each in its own short transaction**, repeated while a batch comes back full. One large `DELETE` on a first run would hold its locks for long, write a huge WAL that replicas fall behind on, and start over if interrupted. PostgreSQL has no `DELETE ... LIMIT`, so the keys are chosen with `SELECT ... LIMIT` first; composite keys are compared as rows.
- **The inbox must remember longer than a dead letter can live.** A second copy of a message may wait in a dead letter queue and be sent back on its last day. If the inbox has forgotten the first copy by then, the message is handled twice. The application refuses to start unless `InboxRetention` is longer than `DeadLetterRetention`; 30 days against 14.
- **A key whose request never finished is given back after 10 minutes**, so a retry is no longer 409 for ever. A retry then runs its request again, so each key given back is logged as a warning. Transfers and deposits find what the first request did since [ADR 0037](0037-idempotency-key-bound-to-the-operation.md); opening an account opens a second one.
- **A waiting outbox row is never removed,** however old: it may be a money movement nobody has heard of yet. Its age is already an alarm ([ADR 0031](0031-what-the-bank-measures.md)).

## Alternatives considered

- **One job that knows every table:** simpler to read, but code in `Banking.Web` deleting from every module's schema.
- **One `DELETE` per table:** fine on a small table, harmful on the first run against a large one.
- **Partitioning by date and dropping old partitions:** the cheapest removal at scale, but heavy for tables kept for days. Worth it if the tables grow large.
- **Never giving abandoned keys back:** no request runs twice, but a customer can never retry. Chosen with the cost in sight, and the cost was closed for money by ADR 0037.
- **A dead letter TTL by broker policy instead of a queue argument:** can be changed later. A queue argument keeps the topology in code, as in [ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md).

## Consequences

- The tables that grow stay bounded by their retention periods.
- A new module's outbox and inbox are cleaned without any code of its own.
- **Known limitations:**
  - **The dead letter TTL is a queue argument,** which cannot be changed in place; changing it means deleting the queue.
  - **No index on `published_at` or `handled_at`.** The jobs scan tables bounded by their retention, once an hour. Not measured to need one.
  - Cutoffs use the application's clock, and some columns are written with the database's. Milliseconds do not matter at hours and days.
  - **Several instances may clean at the same time.** One waits for the other's locks and then finds nothing to remove. This is harmless, only wasted work.
  - Audit records have no retention period; banking law sets one.
