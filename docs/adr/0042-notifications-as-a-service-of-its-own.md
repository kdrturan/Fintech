# 0042. Take Notifications out of the monolith, with a database of its own

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

[ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md) chose a modular monolith and said one module would be extracted later, to show that the boundaries hold. Notifications is the candidate:

- It moves no money. Its failure must never stop a transfer.
- It already learns everything from events ([ADR 0025](0025-notifications-module-fed-by-events.md)); the asynchronous boundary exists.
- Its load is different: a campaign day sends thousands of e-mails while the number of transfers stays the same.

The Ledger and Transfers share one transaction ([ADR 0014](0014-synchronous-transfers-and-recovery.md)). Taking them apart would mean a saga. That is why only one module leaves.

The order was **change first, then move**: sending after the commit ([ADR 0039](0039-e-mails-sent-after-the-commit.md)), the address from Identity ([ADR 0040](0040-the-address-is-asked-for-when-sending.md)), service identity ([ADR 0041](0041-services-sign-in-as-themselves.md)) and published keys ([ADR 0038](0038-signing-keys-published-with-key-ids.md)) were all built inside the monolith, with green tests, before anything moved. If the move had broken something, the cause could only have been the move.

## Decision

**Same repository, a new host.** `src/Services/Notifications/Banking.Notifications.Service` loads the module's four projects, which stay in `src/Modules` unchanged apart from comments. `Banking.Api` no longer references any of them.

- An architecture test gives every module exactly **one** host. Two processes reading one queue into two databases would each show customers half of their notifications.
- The host sees the other modules only through their `Contracts`, as before. The two `Program.cs` files repeat about 15 lines of pipeline; the order matters, and it stays visible in each host.
- Telemetry and logs take the service name as a parameter (`banking-api`, `banking-notifications`), or the dashboard shows two processes as one.

**A database of its own on the same server:** `banking_notifications`, with `notifications_owner` and `notifications_app` ([ADR 0033](0033-an-owner-role-and-an-application-role.md)'s pattern).

- PostgreSQL lets every role connect to every database (`PUBLIC` has `CONNECT`). Both init scripts run `REVOKE CONNECT ON DATABASE ... FROM PUBLIC`: `notifications_app` cannot connect to `banking`, and `banking_app` cannot connect to `banking_notifications`.
- Moving it to another server is a connection string.

**The service talks to the bank in three ways only:** events from the same exchange, into the **same queue** (`notifications`) and the same inbox; `GET /.well-known/jwks.json` to validate tokens, with no private key; and the two `/internal` endpoints for its token and the address.

**Rate limits are shared:** the same Valkey and the same keys as the API ([ADR 0032](0032-rate-limits-counted-in-valkey.md)). A customer's 300 requests a minute are one allowance, not two.

**A service with no keys is not ready.** In the monolith the public keys were always at hand; the service reads them from the bank. Restarted while the bank is down, it would answer 401 to valid tokens, which clients read as "signed out". `SigningKeysHealthCheck` keeps `/health/ready` at 503 until the keys have been read once, so no traffic is sent to it. A service that already has them stays ready while the bank is down.

**The move loses no message and sends none twice** ([move-notifications.md](../move-notifications.md)):

1. The old monolith stops. Events wait in the durable, bound queue.
2. The new monolith starts. Money moves; events pile up.
3. `db/move-notifications.sh` copies the rows with `pg_dump` and `pg_restore` in one transaction: notifications, **the inbox**, and the migration history. Without the inbox, a message the broker gives again would tell a customer twice.
4. The service starts and reads what waited.

`MoveNotificationsTests` runs the same steps with the same script.

## Alternatives considered

- **A separate repository, with the contracts as a NuGet package:** real independence, at the cost of a package pipeline, version matching and two CIs.
- **The same binary with a role switch** (`--role notifications`): looks separate, is not: the same deployment and the same dependencies.
- **The same database, a role of its own:** no data to move, but backups, connection limits and upgrades stay shared. Half a separation.
- **A second PostgreSQL container:** the most realistic, and one connection string away from what we chose; locally and in tests it doubles the containers.

## Consequences

- **The services stay apart when one is down** (`ExtractionFailureScenarioTests`):
  - Notifications down: money still moves, only `/notifications` fails with 502, events wait in the queue, and each customer is told once when it is back.
  - The bank down: customers still read their notifications with the keys read before; e-mails wait without counting an attempt and leave once the bank is back.
- [ADR 0033](0033-an-owner-role-and-an-application-role.md)'s "modules can read each other's tables" is closed for Notifications. The modules left in the monolith still share one role.
- Each integration test class now has two databases and two connection pools; the test server allows 800 connections.
- **Known limitations:**
  - **On a new installation** events published before the service has run once have no queue yet; they go to `banking.events.unrouted` and nobody is told.
  - **No way back after step 4:** the old schema does not know which e-mails were sent. Stopping the service is enough; the queue waits.
  - Both hosts use the same version of `Banking.Web` and `Banking.Messaging`. Less independent than separate repositories, on purpose.
  - A caller that ignores readiness and asks a service with no keys gets 401, not 503.
