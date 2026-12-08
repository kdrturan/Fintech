# 0035. Set aside what keeps failing, and send it back with an operator tool

- **Status:** Accepted
- **Date:** 2026-12-08

## Context

Three things could get stuck, and each held up others or had no way back:

- **The outbox relay** ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md)): a message the broker always refused stopped every round, and the events behind it were never published.
- **The recovery job** ([ADR 0014](0014-synchronous-transfers-and-recovery.md)): a round was all or nothing. A transfer that threw every time rolled back its whole batch on every round.
- **Consumers** ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)): a message in a dead letter queue stayed there unless someone moved it by hand.

## Decision

**The relay sets aside a message only when the broker refuses it.**

- A nack, or a message the broker returns because no queue takes it, is the message's fault. The publisher turns RabbitMQ's `PublishException` into `MessageRefusedException`, which the relay knows, and it counts an attempt.
- A broker that cannot be reached is not the message's fault and counts nothing. Counting it would set aside the whole outbox during a ten-minute outage, one message per round, for a person to give back one by one. A test cuts the broker off for six rounds and finds no attempt counted.
- A refused message waits before its next attempt: 5 seconds, doubled each time (`OutboxRelay:RetryDelay`). It leaves the relay's query while it waits (`next_attempt_at`), so the messages behind it go on. Without the wait, five refusals took five seconds. A clustered broker can refuse every publish for a few seconds while a quorum queue elects its leader.
- After 5 attempts (`OutboxRelay:MaxAttempts`, about 75 seconds after the first refusal) it is set aside: `failed_at`, `attempts` and `last_error`. The relay skips it, `banking.outbox.set_aside` counts it, and an error is logged. Cleanup never removes it ([ADR 0034](0034-retention-each-module-removes-its-own-rows.md)).
- A round still stops at the first refusal, so one refusal that affects every message costs one attempt, not one per message.

**The recovery job finishes each transfer in a transaction of its own.**

- Candidates are chosen without locks. Each is then locked with `FOR UPDATE SKIP LOCKED`, posted, saved and committed alone.
- A transfer that throws rolls back only itself. A separate update counts the attempt and keeps the error. After 5 attempts (`TransferRecovery:MaxAttempts`) it is set aside (`recovery_set_aside_at`), logged as an error, and no longer sent to the Ledger.
- The attempts are the job's knowledge, not the transfer's. They are shadow properties in EF Core: columns in the table, nothing in the domain class.

**An operator tool sends things back:** `tools/Banking.Ops`, a command line run by someone with broker or database access.

- `dead-letters replay <consumer> [--message <id>]`:
  - Both queues are checked first (passive declare), so a misspelled consumer name moves nothing.
  - Each message goes to **that consumer's own queue**, through the default exchange. Publishing to the events exchange again would deliver it to every consumer, and Audit would record the event twice.
  - The broker's `x-` headers are dropped. An old `x-delivery-count` would make the consumer give up at the first failure. The message's own headers (`traceparent`) stay.
  - The tool publishes with a confirm first and acknowledges the dead letter after. Dying in between leaves a copy in both places, never in neither; the inbox recognises the second.
- `outbox release <module> [--message <id>]` gives refused messages back to the relay with their attempts counted from zero. That includes messages set aside and those still waiting for their next attempt: once the cause is fixed there is no reason to wait 40 more seconds. The module name becomes a schema name in SQL and cannot be a parameter, so it must match `^[a-z_]+$`.

## Alternatives considered

- **Count every failed publish** (as first planned): an outage sets aside the whole outbox.
- **No wait between attempts:** a refusal lasting a few seconds sets messages aside.
- **An HTTP endpoint for replays:** a public surface and an authorization model for an operator's job.
- **Shovel or the management UI:** sends to the events exchange or needs a person to clear the headers by hand.
- **Moving the recovery attempts into the domain:** the transfer would carry the job's bookkeeping.

## Consequences

- A message or a transfer that keeps failing no longer holds up the others, and an operator can send it back once the cause is fixed. The consumer-down scenario of phase 4 now ends with the notification delivered.
- [ADR 0014](0014-synchronous-transfers-and-recovery.md)'s "a round is all or nothing" limitation is closed.
- **Known limitations:**
  - **Events can be published out of order** after a refusal: the messages behind a waiting one go first. Consumers do not assume an order.
  - A refusal that lasts longer than about 75 seconds still sets messages aside.
  - A transfer set aside by the recovery job is given back with SQL; the tool has no command for it.
  - The recovery error kept in the table is not masked. The Ledger's errors hold ids, not personal data.
  - Replaying one message from a large dead letter queue holds the skipped ones unacknowledged until the end.
