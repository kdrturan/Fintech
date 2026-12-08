# 0023. RabbitMQ topology and idempotent consumers

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

The relays publish at least once ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md)): the same message can arrive twice. A consumer can also fail halfway: its database restarts, or the message is broken and no retry will ever fix it. Each consumer needs the events it cares about, without taking them away from the others, and one consumer's trouble must not hold up another.

## Decision

**Topology**, declared by every channel that needs it (declaring is idempotent, so a fresh broker needs no setup script):

- **One topic exchange, `banking.events`.** The routing key is the event type (`ledger.account_credited.v1`).
- **Its alternate exchange, `banking.events.unrouted`**, keeps every message that no queue is bound for. Without it the broker would drop such a message silently, while the outbox counts it as published. Publishes are also `mandatory`.
- **A durable quorum queue per consumer**, `banking.events.<consumer>`, bound to exactly the event types it wants. Notifications binds four types, Audit binds `#` (everything). Each gets its own copy of every event.
- **A dead letter queue per consumer**, `banking.events.<consumer>.dead`, behind a direct exchange `banking.events.dead`. The consumer's queue has:
  - `x-delivery-limit: 4`: five deliveries in all, since the broker counts returns, not deliveries (measured).
  - `x-dead-letter-strategy: at-least-once` with `x-overflow: reject-publish`: a dead letter leaves the queue only once the dead letter queue has stored it. The default (at most once) would drop it.
- **Messages are persistent.** Their properties carry the message id, the type, and an `occurred_at` header in Unix milliseconds. The AMQP timestamp holds whole seconds only, too coarse for an audit trail.
- **Two connections, one for publishing and one for consuming.** When RabbitMQ slows a connection down (flow control, for example when memory runs short), a consumer on the same connection could not acknowledge, and the queue could not drain.

**Consumers** (`AddMessageConsumer<TContext, THandler>(name, bindings)`):

- **An inbox in the consumer's schema:** `inbox (message_id, consumer)`. For each delivery, in one transaction:
  1. Insert the inbox row with `ON CONFLICT DO NOTHING`. Zero rows inserted means the message was already handled: acknowledge and stop.
  2. Run the handler.
  3. Save and commit.

  The inbox row comes **first**. A second copy of the message, handled by another instance at the same moment, waits on that insert until the first transaction ends.
- **Acknowledge after the commit.** If the process dies before the acknowledgement, the message comes again and the inbox recognises it. Acknowledging before the commit could lose it.
- **On failure the message goes back after a wait:** 1, 2, 4 and 8 seconds, so five deliveries ride out about 15 seconds of trouble, such as a database restart. It goes back with `basic.reject` and requeue, not `basic.nack`: RabbitMQ 4 counts a reject towards the delivery limit and a nack with requeue not at all. A nacked message came back 133 times in 1.5 seconds (measured). After the fifth delivery the queue dead-letters it with `x-first-death-reason: delivery_limit`.
- **A message that can never be handled goes to the dead letter queue at once** (`rejected`): one without a message id, one that is not JSON, or one that does not fit its contract (`UnreadableMessageException`). Retrying would not change it.
- **One message at a time per consumer**, with a prefetch of 10.

## Alternatives considered

- **Classic mirrored queues:** removed in RabbitMQ 4. Quorum queues are the durable queue type, and only they count deliveries.
- **A retry queue with a TTL, or the delayed-message plugin:** the wait happens in the broker, not in the consumer, so a failing message does not hold up the ones behind it. More moving parts; kept for later.
- **One queue shared by all consumers:** they would compete for messages instead of each getting a copy, and one slow consumer would hold up the others.
- **Exactly-once delivery:** not available across a database and a broker without a distributed transaction. At least once plus an inbox gives the same effect.
- **An exchange per module:** more topology for no gain at this size. The routing key already names the module.

## Consequences

- Each consumer handles each event once, whatever the relay or the broker does. Tests deliver the same message twice in a row and twice at the same moment.
- One consumer's failure does not affect another. A test makes Notifications unable to store: Audit records every event, and Notifications' message waits in its dead letter queue.
- Nothing is lost silently: an event no queue wants waits in `unrouted`, and a message no retry fixes waits in a dead letter queue for a person.
- Integration tests use a real RabbitMQ in a container, with an exchange per test class so classes do not see each other's messages ([ADR 0016](0016-integration-test-database-per-class.md)).
- **Known limitations:**
  - **No tool to send dead letters back.** Today a person moves them in the management UI or with a shovel. A small replay command is planned. *Closed in phase 5:* `tools/Banking.Ops dead-letters replay` ([ADR 0035](0035-set-aside-what-keeps-failing.md)).
  - **A failing message holds up the messages behind it** for about 15 seconds, because the wait happens in the consumer.
  - **An outage longer than about 15 seconds dead-letters messages.** They are not lost, but someone has to send them back.
  - **No ordering:** a message that goes back to the queue goes to its end.
  - **Queue arguments cannot be changed in place:** changing `MaxDeliveries` makes the broker refuse the existing queue. In production such arguments belong in a broker policy.
  - **A consumer added later does not receive older events:** those waited in `unrouted`, not in its queue.
  - **Inbox rows are never deleted** (phase 5). *Closed in phase 5:* after 30 days, longer than a dead letter lives (14 days) ([ADR 0034](0034-retention-each-module-removes-its-own-rows.md)).
  - **The consumer's reconnect loop is not tested:** cutting a connection in a test needs a broker under the test's control.
  - **Messages carry no trace context yet** (`traceparent`, phase 5 with OpenTelemetry). *Closed in phase 5:* [ADR 0030](0030-traces-across-the-outbox-and-the-broker.md).
