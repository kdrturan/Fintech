# 0046. Raise alarms in Prometheus, from rules tested like code

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

Since phase 5 the bank measures itself ([ADR 0031](0031-what-the-bank-measures.md)), but the numbers only sat on a screen. Nobody heard when they went wrong. Worse, if the nightly reconciliation did not run at all, nothing said so ([ADR 0036](0036-daily-ledger-reconciliation.md)). Both ADRs left "no alert rules" as a limitation for phase 6.

## Decision

**Prometheus 3 evaluates 19 rules every 30 seconds** ([deploy/prometheus/rules.yml](../../deploy/prometheus/rules.yml)), in four groups: money, audit, messages, platform. It receives the metrics through the collector ([ADR 0045](0045-a-collector-between-the-processes-and-what-reads-them.md)).

**Two severities:**

| Severity | Means |
|---|---|
| `critical` | Now, also at night: money or the audit log is in doubt, or customers cannot use the bank |
| `warning` | Today: something waits, and nothing is lost yet |

If everything is critical, nobody takes it seriously. Valkey being down is critical (nobody can sign in, [ADR 0032](0032-rate-limits-counted-in-valkey.md)); RabbitMQ being down is a warning, because events wait in the outbox.

**`for:` follows what a short blip costs.** A ledger difference fires at once; an unreachable database after 2 minutes; an unreachable broker after 5.

**"No value" is not "all is well".** A process that died shows no bad number, it shows none, and a rule like "errors > 0" stays silent for ever. Some rules therefore look for absence (`absent(...)`, `ProcessNotReporting`), and three metrics were added so that a rule has something to look at:

| Metric | Why |
|---|---|
| `banking.reconciliation.last_run_timestamp` | Zero differences can mean "all agree" or "nobody looked for three days". `LedgerNotReconciled` fires after 26 hours |
| `banking.transfers.set_aside` | A transfer the recovery job gave up on was only a log line |
| `banking.health.healthy` | `/health/ready` answers and forgets. A rule asks "for how long?". The health checks run every 30 seconds and report here |

Each has no value before its first measurement, not 0 ([ADR 0031](0031-what-the-bank-measures.md)).

**Dead letters are counted by RabbitMQ itself:** how many wait now, not how many ever arrived. When they are sent back ([ADR 0035](0035-set-aside-what-keeps-failing.md)) the alarm ends by itself.

**Every alarm has a runbook** in [alerts.md](../alerts.md): what it means and what to do first.

**Rules are tested twice, in CI:**

| Test | Shows |
|---|---|
| `promtool test rules` ([rules.test.yml](../../deploy/prometheus/rules.test.yml)) | Given these series, the rule fires at this minute and not before |
| `AlertRulesTests` (C#) | Every metric a rule names exists in the bank; every alarm has its section in `alerts.md`; every health check has a rule |

The second exists because the most dangerous failure of an alarm is silent: a metric renamed in code leaves a rule that looks at nothing, and it never fires again.

**Nobody is told yet.** Sending an alarm to a person is Alertmanager's work, and whom, by which road and at what hour is for the bank's organisation to decide. `alerts.md` describes that step, and the watch over Prometheus itself.

## Alternatives considered

- **Alerts in the Aspire Dashboard:** it has none; it is a development tool.
- **Our own counter of dead letters:** it says how many ever arrived, so the alarm would never end.
- **One severity:** every alarm wakes someone at night, and soon none does.
- **Alertmanager and paging now:** a question for the organisation, not for the code.

## Consequences

- Money in doubt, a broken audit chain, a stopped reconciliation, waiting messages and a dead process each raise an alarm. Four were raised for real while building it: dead letters, Valkey stopped, a process killed, a check failing.
- [ADR 0031](0031-what-the-bank-measures.md)'s and [ADR 0036](0036-daily-ledger-reconciliation.md)'s limitations are closed.
- **Known limitations:**
  - **Nobody is told.** Someone has to look at the Alerts page.
  - **If Prometheus stops, every alarm is silent.** The usual answer is an alarm that is always on, watched by a service outside.
  - **The thresholds are guesses** (5 minutes, 5 % of requests). Real traffic will move them.
  - An alarm can stay on for about 5 minutes after its cause is fixed, if the process that would report it died just before.
