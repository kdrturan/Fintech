# Roadmap

Each phase ends with working, tested software and the ADRs for the decisions it required.

| Phase | Scope | Status |
|---|---|---|
| 0 | Solution skeleton, build rules, architecture tests, local PostgreSQL, CI | Done |
| 1 | **Domain:** `Money`, `Currency`, accounts, balanced journal entries, transfer workflow; unit tests | Done |
| 2 | **Persistence and API:** EF Core, transactions and isolation, idempotent `Post` and idempotent HTTP API, optimistic concurrency, concurrent-transfer integration tests, stuck-transfer recovery | Done |
| 3 | **Identity:** registration, JWT access and refresh tokens, roles, account ownership authorization, per-user idempotency keys, account history | Done |
| 4 | **Messaging:** transactional outbox, RabbitMQ, idempotent consumers, Notifications module, audit log with a hash chain | Done |
| 5 | **Operations:** Serilog, OpenTelemetry, Redis, rate limiting, daily ledger reconciliation job, database roles, cleanup jobs | Next |
| 6 | **Extraction:** Notifications as a separate service, deployment docs, architecture diagrams | |

Later modules (Customers/KYC, Payments) slot in after phase 3 and reuse the Ledger's posting API.

## Phase 2 in numbers

Five endpoints, three database schemas, 158 tests (98 unit, 14 architecture, 46 integration). ADRs [0010](adr/0010-persistence-with-ef-core.md) to [0016](adr/0016-integration-test-database-per-class.md).

## Phase 3 in numbers

Twelve endpoints, four database schemas (`identity` is new), 263 tests (112 unit, 19 architecture, 132 integration). ADRs [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md) to [0021](adr/0021-account-history-with-keyset-pages.md); [0020](adr/0020-idempotency-keys-per-user.md) amends [0012](adr/0012-idempotency.md).

Closed from phase 2: idempotency keys are per user, `POST /accounts` is idempotent, and after a replayed 500 the customer sees in the account history whether the money moved.

## Phase 4 in numbers

Thirteen endpoints (`GET /notifications` is new), six database schemas (`notifications` and `audit` are new), ten event types from three modules, two consumers, 428 tests (174 unit, 26 architecture, 228 integration). ADRs [0022](adr/0022-integration-events-through-a-transactional-outbox.md) to [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md).

Closed from phase 3: the teller who paid cash in is in the `ledger.cash_deposited.v1` event and in the audit log ([ADR 0026](adr/0026-audit-log-fed-by-events.md)).

## Carried forward

Known limitations, each recorded in its ADR, and the phase that picks it up:

| Limitation | ADR | Phase |
|---|---|---|
| Idempotency keys never expire; a key held by a process that died answers 409 until it is cleaned up | [0012](adr/0012-idempotency.md) | 5 (cleanup job) |
| One transfer that always throws blocks its recovery batch | [0014](adr/0014-synchronous-transfers-and-recovery.md) | 5 |
| Recovery settings are not validated at startup | [0014](adr/0014-synchronous-transfers-and-recovery.md) | small follow-up |
| Stored balances are not yet reconciled against the postings | [0009](adr/0009-double-entry-ledger-model.md) | 5 (reconciliation job) |
| Sign-in can be probed: answer timing and lockout reveal which e-mails exist, and a stranger can lock a customer out | [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md) | 5 (rate limiting) |
| No two-factor authentication | [0017](adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md) | later |
| Used and expired refresh tokens are never deleted | [0018](adr/0018-access-and-refresh-tokens.md) | 5 (cleanup job) |
| Sessions have no absolute lifetime | [0018](adr/0018-access-and-refresh-tokens.md) | small follow-up |
| One signing key and no key ids, so rotating it signs everyone out | [0018](adr/0018-access-and-refresh-tokens.md) | 6 |
| 401 and 403 from the authorization middleware have no `errorCode` | [0019](adr/0019-authorization-roles-and-account-ownership.md) | small follow-up |
| Two tellers sending the same deposit with the same key pay it in twice | [0020](adr/0020-idempotency-keys-per-user.md) | later |
| Account history shows no counterparty or description | [0021](adr/0021-account-history-with-keyset-pages.md) | Customers module |
| There is no list of transfers: after a 500 with no money moved, "not yet" looks like "did not happen" | [0021](adr/0021-account-history-with-keyset-pages.md) | later |
| The history cursor reveals roughly how many postings the bank makes | [0021](adr/0021-account-history-with-keyset-pages.md) | later |
| A message the broker always refuses blocks its relay | [0022](adr/0022-integration-events-through-a-transactional-outbox.md) | 5 |
| Published outbox rows and inbox rows are never deleted | [0022](adr/0022-integration-events-through-a-transactional-outbox.md), [0023](adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | 5 (cleanup job) |
| `/health` does not check the broker | [0022](adr/0022-integration-events-through-a-transactional-outbox.md) | 5 |
| Messages carry no trace context | [0023](adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | 5 (OpenTelemetry) |
| No tool to send dead-lettered messages back; an outage longer than about 15 seconds dead-letters messages | [0023](adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | 5 |
| A failing message holds up the ones behind it for about 15 seconds | [0023](adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | later (retry queue) |
| Notifications are sent before the commit, and nothing is really sent yet | [0025](adr/0025-notifications-module-fed-by-events.md) | 6 |
| The application connects as the owner of the audit table and can switch its triggers off | [0026](adr/0026-audit-log-fed-by-events.md) | 5 (database roles) |
| Audit records have no retention period | [0026](adr/0026-audit-log-fed-by-events.md) | later |
| The audit chain key sits with the application; records removed from the end are seen only in the logs; no key rotation | [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md) | later (KMS, external anchoring) |
| The audit verification reads the whole chain every hour | [0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md) | later |
