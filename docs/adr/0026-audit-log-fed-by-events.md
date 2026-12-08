# 0026. Audit log: an append-only module fed by every event

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

A bank must answer "who did what, to whose money, and when" years later: for an auditor, for internal control, for a customer who disputes a payment. Phase 3 left one such question unanswered: which teller paid cash in ([ADR 0019](0019-authorization-roles-and-account-ownership.md)).

The application log cannot answer it. Logs are sampled, rotated and deleted, and written for developers. An audit trail must be complete and must not change.

## Decision

- **A separate Audit module, `audit` schema, fed only by events** ([ADR 0024](0024-what-modules-announce.md)). Modules do not know it exists. Its queue binds `#`: **every event**, including the ones a future module will publish before anyone tells Audit about them.
- **One record per event**, unique by message id, with:
  - `event_type`
  - `occurred_at`: when it happened in the publishing module (from the `occurred_at` header, in milliseconds), not when Audit heard of it. `recorded_at` says the latter.
  - **`actor_id`**: who did it. The teller of a deposit, the customer who asked for a transfer.
  - **`user_id`**: whose it was. The owner of the account, the user of the session.
  - **`subject`**: what it happened to, such as `account:<id>`, `transfer:<id>`, `session:<id>` or `user:<id>`.
  - **`payload`**: the event itself.
- **"Who did it" and "whose" are different questions,** and a record states only what the event says:
  - A credit names its owner but no actor: the `CashDeposited` or `TransferCompleted` with the same operation id says who caused it.
  - A failed sign-in names the user whose e-mail was typed, never as the actor: it may not have been them.
- **An empty id is rejected, a missing one is allowed.** `Guid.Empty` is an event that lost who it was about; such a message goes to the dead letter queue for a person instead of being recorded as fact. A null actor means "the event does not say".
- **An event Audit has no mapping for is still recorded**, with its type, time and payload, and no parties. Text that is not JSON goes to the dead letter queue.
- **Append-only in the database, not in code:** a trigger function refuses `UPDATE` and `DELETE` on `audit.records` row by row, and a statement trigger refuses `TRUNCATE`, which fires no row triggers. Both raise `P0001` with "append-only".
- **What is not recorded:**
  - Reads (`GET`): too many; access logs are a phase 5 topic.
  - Rejected requests that produce no event.
  - Sign-ins with an unknown e-mail ([ADR 0024](0024-what-modules-announce.md), KVKK).

## Alternatives considered

- **Each module writes its own audit rows in its own transaction:** immediate, but every module would either write into the `audit` schema ([ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md)) or keep an audit table of its own, scattered across schemas.
- **The application log (Serilog):** free, and the wrong tool, for the reasons above.
- **Enforcing append-only only in code** (no update methods on the entity): one `ExecuteSql` or one script bypasses it.
- **Database permissions alone** (the application's role may only `INSERT` and `SELECT`): the right production setup, and measured to work, but the application connects as the owner of the tables today. It is planned with the database roles of phase 5; the triggers protect until then. Done in phase 5, in addition to the triggers ([ADR 0033](0033-an-owner-role-and-an-application-role.md)).

## Consequences

- "Who paid this cash in?" is a query: the `cash_deposited` record of the account names the teller as its actor.
- A record arrives a moment after the change (eventual consistency), but always arrives: a committed change is always announced ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md)).
- A new module's events are audited from the first one.
- **Known limitations:**
  - **The owner of the table can switch the triggers off** (`ALTER TABLE ... DISABLE TRIGGER`) and change rows. Measured: a role with only `INSERT` and `SELECT` cannot. The hash chain ([ADR 0027](0027-audit-hash-chain-with-a-key-outside-the-database.md)) makes such a change visible; database roles (phase 5) prevent it. *Closed in phase 5:* the application connects as a role that may only add and read records ([ADR 0033](0033-an-owner-role-and-an-application-role.md)).
  - **Records are kept forever;** there is no retention period yet. Banking law sets one, and personal data in old records will then need handling (KVKK).
  - **No API reads the audit log.** An auditor queries the database.
