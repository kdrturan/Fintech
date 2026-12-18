# Roadmap

Each phase ends with working, tested software and the ADRs for the decisions it required.

| Phase | Scope | Status |
|---|---|---|
| 0 | Solution skeleton, build rules, architecture tests, local PostgreSQL, CI | Done |
| 1 | **Domain:** `Money`, `Currency`, accounts, balanced journal entries, transfer workflow; unit tests | Done |
| 2 | **Persistence and API:** EF Core, transactions and isolation, idempotent `Post` and idempotent HTTP API, optimistic concurrency, concurrent-transfer integration tests, stuck-transfer recovery | Done |
| 3 | **Identity:** registration, JWT access and refresh tokens, roles, account ownership authorization, per-user idempotency keys, account history | Done |
| 4 | **Messaging:** transactional outbox, RabbitMQ, idempotent consumers, Notifications module, audit log with a hash chain | Done |
| 5 | **Operations:** health checks, Serilog, OpenTelemetry, bank metrics, rate limiting in Valkey, database roles, cleanup jobs, setting aside what keeps failing, daily ledger reconciliation, idempotency keys bound to the operation | Done |
| 6 | **Extraction:** Notifications as a separate service, deployment docs, architecture diagrams | Next |

Later modules (Customers/KYC, Payments) slot in after phase 3 and reuse the Ledger's posting API.

## Phase 2 in numbers

Five endpoints, three database schemas, 158 tests (98 unit, 14 architecture, 46 integration). ADRs [0010](adr/0010-persistence-with-ef-core.md) to [0016](adr/0016-integration-test-database-per-class.md).

## Phase 3 in numbers

Twelve endpoints, four database schemas (`identity` is new), 263 tests (112 unit, 19 architecture, 132 integration). ADRs [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md) to [0021](adr/0021-account-history-with-keyset-pages.md); [0020](adr/0020-idempotency-keys-per-user.md) amends [0012](adr/0012-idempotency.md).

Closed from phase 2: idempotency keys are per user, `POST /accounts` is idempotent, and after a replayed 500 the customer sees in the account history whether the money moved.

## Phase 4 in numbers

Thirteen endpoints (`GET /notifications` is new), six database schemas (`notifications` and `audit` are new), ten event types from three modules, two consumers, 428 tests (174 unit, 26 architecture, 228 integration). ADRs [0022](adr/0022-integration-events-through-a-transactional-outbox.md) to [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md).

Closed from phase 3: the teller who paid cash in is in the `ledger.cash_deposited.v1` event and in the audit log ([ADR 0026](adr/0026-audit-log-fed-by-events.md)).

## Phase 5 in numbers

The same thirteen endpoints, with liveness and readiness beside them. Six database schemas, now behind two database roles. Eight bank metrics. Eight cleanup jobs. One nightly reconciliation. One operator tool (`tools/Banking.Ops`). 586 tests (220 unit, 26 architecture, 340 integration). ADRs [0028](adr/0028-health-liveness-and-readiness.md) to [0037](adr/0037-idempotency-key-bound-to-the-operation.md); [0037](adr/0037-idempotency-key-bound-to-the-operation.md) amends [0012](adr/0012-idempotency.md) and [0020](adr/0020-idempotency-keys-per-user.md).

Closed from earlier phases:

- Idempotency-Keys, published outbox rows, handled inbox rows and ended sessions are removed after their retention. A key whose process died is given back after 10 minutes ([ADR 0034](adr/0034-retention-each-module-removes-its-own-rows.md)). Since [ADR 0037](adr/0037-idempotency-key-bound-to-the-operation.md), a retry of a transfer or a deposit then finds the first attempt instead of moving the money again.
- A message the broker always refuses, and a transfer that always throws, are set aside after 5 attempts instead of holding up the others. Dead letters can be sent back ([ADR 0035](adr/0035-set-aside-what-keeps-failing.md)).
- Stored balances are reconciled against the postings every night ([ADR 0036](adr/0036-daily-ledger-reconciliation.md)).
- One address can no longer guess a customer's password or lock them out ([ADR 0032](adr/0032-rate-limits-counted-in-valkey.md)).
- The application connects as a role that cannot change the audit records or switch their triggers off ([ADR 0033](adr/0033-an-owner-role-and-an-application-role.md)).
- Messages carry the trace of the request that caused them ([ADR 0030](adr/0030-traces-across-the-outbox-and-the-broker.md)). Readiness looks at the broker ([ADR 0028](adr/0028-health-liveness-and-readiness.md)).
- Recovery settings are validated at startup. Sessions end 30 days after sign-in. A 401 or 403 has an `errorCode` ([ADR 0028](adr/0028-health-liveness-and-readiness.md)).

## Carried forward

Known limitations, each recorded in its ADR, and the phase that picks it up:

| Limitation | ADR | Phase |
|---|---|---|
| Answer timing reveals which e-mails exist; an attack from many addresses can still reach the lockout | [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md), [0032](adr/0032-rate-limits-counted-in-valkey.md) | later |
| No two-factor authentication, device recognition or CAPTCHA | [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md), [0032](adr/0032-rate-limits-counted-in-valkey.md) | later |
| One signing key and no key ids, so rotating it signs everyone out | [0018](adr/0018-access-and-refresh-tokens.md) | 6 |
| No "sign out everywhere"; a password change ends no session | [0028](adr/0028-health-liveness-and-readiness.md) | later |
| Two tellers sending the same deposit with the same key pay it in twice | [0020](adr/0020-idempotency-keys-per-user.md) | later |
| Account history shows no counterparty or description | [0021](adr/0021-account-history-with-keyset-pages.md) | Customers module |
| There is no list of transfers: after a 500 with no money moved, "not yet" looks like "did not happen" | [0021](adr/0021-account-history-with-keyset-pages.md) | later |
| The history cursor reveals roughly how many postings the bank makes | [0021](adr/0021-account-history-with-keyset-pages.md) | later |
| A failing message holds up the ones behind it for about 15 seconds | [0023](adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | later (retry queue) |
| Notifications are sent before the commit, and nothing is really sent yet | [0025](adr/0025-notifications-module-fed-by-events.md) | 6 |
| Audit records have no retention period | [0026](adr/0026-audit-log-fed-by-events.md) | later |
| The audit chain key sits with the application; records removed from the end are seen only in the logs; no key rotation | [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md) | later (KMS, external anchoring) |
| The audit verification reads the whole chain every hour | [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md) | later |
| With a teller configured, the application does not start while the database is down | [0028](adr/0028-health-liveness-and-readiness.md) | closed in 6: it starts, and tries again |
| A 500 has no `errorCode` | [0028](adr/0028-health-liveness-and-readiness.md) | later |
| Masking knows e-mail addresses and secret names only; exception texts are not masked | [0029](adr/0029-logs-through-serilog-masked-and-sent-over-otlp.md) | Cards module (PAN mask) |
| The last batch of logs may be lost when the process exits at once | [0029](adr/0029-logs-through-serilog-masked-and-sent-over-otlp.md) | later |
| A `traceparent` from the internet is trusted | [0030](adr/0030-traces-across-the-outbox-and-the-broker.md) | 6 (gateway) |
| No alert rules, and nothing says the reconciliation did not run | [0031](adr/0031-what-the-bank-measures.md), [0036](adr/0036-daily-ledger-reconciliation.md) | closed in 6: [alerts.md](alerts.md) |
| Behind a proxy every caller shares its address until forwarded headers are set up for it; one Valkey server | [0032](adr/0032-rate-limits-counted-in-valkey.md) | 6 (deployment) |
| Modules can read each other's tables; database passwords are local defaults | [0033](adr/0033-an-owner-role-and-an-application-role.md) | 6 (a role per service, secrets) |
| The dead letter TTL is a queue argument and cannot be changed in place | [0034](adr/0034-retention-each-module-removes-its-own-rows.md) | later (broker policy) |
| After a refusal events can be published out of order; a transfer set aside by recovery is given back with SQL | [0035](adr/0035-set-aside-what-keeps-failing.md) | later |
| The reconciliation's long transaction holds back VACUUM | [0036](adr/0036-daily-ledger-reconciliation.md) | later (read replica) |
| A retry of `POST /accounts` after its key was given back opens a second, empty account | [0037](adr/0037-idempotency-key-bound-to-the-operation.md) | later |
