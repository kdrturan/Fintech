# 0031. Metrics: what the bank measures, and when a value means "nobody knows"

- **Status:** Accepted
- **Date:** 2026-12-02

## Context

ASP.NET Core, Npgsql and the runtime already measure request durations, connection pools and garbage collection ([ADR 0030](0030-traces-across-the-outbox-and-the-broker.md)). None of them knows whether transfers fail more often, whether events still leave the outbox, or whether the audit chain is whole. Those are the questions an operator of a bank asks first.

## Decision

- **Each metric comes with the feature it measures.** A metric for something that does not exist yet always shows zero, and zero looks like good news.

  | Metric | Kind | Tags | Since |
  |---|---|---|---|
  | `banking.transfers` | counter | `banking.transfer.status`, `error.type` (the Ledger's code, failed only) | 5.4 |
  | `banking.outbox.oldest_waiting_age` | gauge, seconds | `banking.module` | 5.4 |
  | `banking.consumer.dead_lettered` | counter | `banking.consumer`, `error.type` | 5.4 |
  | `banking.audit.chain_intact` | gauge, 1 or 0 | | 5.4 |
  | `banking.rate_limit.rejected`, `banking.rate_limit.unchecked` | counters | `banking.rate_limit.policy`, `error.type` | [0032](0032-rate-limits-counted-in-valkey.md) |
  | `banking.outbox.set_aside` | gauge | `banking.module` | [0035](0035-set-aside-what-keeps-failing.md) |
  | `banking.reconciliation.differences` | gauge | | [0036](0036-daily-ledger-reconciliation.md) |

- **Tags never carry an account, a user or a message id.** Every distinct value is a time series of its own (high cardinality), and these values are personal data. `error.type` is OpenTelemetry's standard name for "why it failed", and a receiver recognises it.
- **A transfer is counted once, when its final status is stored:**
  - After the request's save succeeds. A request that loses the optimistic-concurrency race ([ADR 0011](0011-concurrency-control.md)) does not count, because the recovery job wrote the result.
  - After the recovery job's commit, not after its `SaveChanges`, which commits nothing yet.
  - Counting in the domain or in `SaveChanges` would count results that never reach the database.
- **The outbox's alarm is the age of its oldest waiting message, not the number waiting.**
  - A broker that is down, a stuck relay and a blocking message all show the same symptom: the oldest message gets older. A thousand messages a fraction of a second old are fine; one message ten minutes old is not.
  - The relay records the oldest message's time after every round, failed rounds included. The gauge computes the age when it is read, so a relay that stops measuring leaves an alarm that keeps growing.
- **A dead letter is counted once, after the reject that sends it there.** A message that fails five times is counted on its last delivery only.
- **"Unknown" is not "fine".** `banking.audit.chain_intact` has no value before the first verification, and loses its value when a verification cannot finish. `banking.reconciliation.differences` has no value before the first run. A missing series is its own alarm (`absent()` in Prometheus); a stale 1 or a default 0 would say "all is well" when nobody looked.
- **Meters come from `IMeterFactory`,** one per module (`Banking.Transfers`, `Banking.Messaging`, ...). Each host has its own, so tests running many hosts in one process see only their own numbers. Telemetry listens to `Banking.*`, so a new module is included without changing `Banking.Web`.

## Alternatives considered

- **The number of waiting outbox messages:** says nothing about whether they are moving.
- **The dead letter queue's depth from the broker:** a good metric too, and RabbitMQ's own exporter gives it. It does not say which consumer gave up or why. Both are worth having.
- **Business metrics** (daily volume, amounts): they need exact numbers and come from the database. Metrics here are for operational health.
- **`new Meter(...)`:** one global meter per name, shared by every host in a test process.

## Consequences

- Seven questions an operator asks have a number, and the alarms that matter are "above 0", "growing" or "missing".
- Counters start from zero when the process restarts; receivers treat a counter that goes back as a restart, which is why every instance has its own id ([ADR 0029](0029-logs-through-serilog-masked-and-sent-over-otlp.md)).
- **Known limitations:**
  - A transfer whose process dies between the commit and the count is not counted. Counting too few is better than too many; the database is the exact source.
  - Counting the recovery job's transfer before its commit is not caught by a test; the rule is kept by a comment.
  - With the relay switched off the outbox age has no value, so "no data" needs an alarm of its own.
  - A relay that last saw nothing waiting and then stops completely reports an age of 0.
  - No alert rules are written: they belong to the monitoring system, and the Aspire Dashboard has none. *Closed in phase 6:* 19 rules in Prometheus, each tested ([ADR 0046](0046-alarms-in-prometheus-tested-like-code.md)).
