# 0037. The Idempotency-Key is bound to the operation: transfers and deposits take their id from it

- **Status:** Accepted. Amends [ADR 0012](0012-idempotency.md) and [ADR 0020](0020-idempotency-keys-per-user.md); departs from [ADR 0008](0008-identifiers.md) for the ids it derives.
- **Date:** 2026-12-08

## Context

The Idempotency-Key filter ([ADR 0012](0012-idempotency.md)) remembers a key only for a while ([ADR 0034](0034-retention-each-module-removes-its-own-rows.md)):

- A completed key is removed after 24 hours.
- A key whose request died with its process is given back after 10 minutes.

After either, a retry with the same key passes the filter and reaches the handler again. Until now each attempt made a new id:

| Operation | Key sent to the Ledger | Retry after the key is gone |
|---|---|---|
| Deposit | a new `Guid.CreateVersion7()` | **pays the money in a second time** |
| Transfer | a new `TransferId` | **opens a second transfer and moves the money again** |

The Ledger already refuses a second journal entry under the same idempotency key, but every attempt sent it a different one. ADR 0012 had named the fix as an alternative ("linking the key to the transfer").

## Decision

- **The id is derived from the key.** It is a **UUIDv8** (RFC 9562), made from the SHA-256 of `"{operation}\n{userId}\n{key}"`: the first 16 bytes, with the version and variant bits set.
  - **The user** comes from the access token, as in [ADR 0020](0020-idempotency-keys-per-user.md). Two customers who choose the same key make two operations.
  - **The operation name** (`transfers.create`, `ledger.deposit`): a transfer's id and a deposit's journal key both end up as the Ledger's idempotency key. Without it, the same key on a deposit and a transfer would collide.
  - **`\n` separates the parts.** An HTTP header cannot contain a line break, and the key comes last, so two different triples cannot give the same text.
  - **UUIDv8, not v5:** v5 is also derived from a name, but with SHA-1. v8 leaves the content to the application, so SHA-256 can be used.
  - A test pins one id that was computed independently.
- **The filter hands the key to the action** after it claims it. `IdempotentOperation.Id(HttpContext, operation)` works only in an `[Idempotent]` action; anywhere else it throws.
- **A deposit posts its journal entry under that id.** A retry finds the entry the first attempt posted.
- **The Ledger compares what it finds.** The key now comes from the client, not from our own code, so "an entry exists under this key" no longer means "it is this entry".
  - The postings are compared as a multiset: account, direction and amount, in any order, `30` equal to `30.00`.
  - A different entry under the key is refused with **422 `idempotency.key_reused`**, the same code the filter uses for a different body.
  - The comparison runs on both paths: when the entry is found before posting, and when the unique index refuses a concurrent one. A test posts the other entry between the lookup and the insert.
- **A transfer looks for itself first:**
  - **Not found:** it is created with the derived id. The primary key refuses a concurrent second one.
  - **Found, but a different request** (requester, source, destination or amount): **422 `idempotency.key_reused`**.
  - **Found and `Pending`:** the first request died after recording it. The retry settles it as the first request would have. The Ledger posts once, and `xmin` decides between the retry and the recovery job ([ADR 0011](0011-concurrency-control.md)).
  - **Found and final:** it is returned as it is. A rejected transfer stays rejected, as a replay would have answered.
- **Opening an account is not bound.** Account lists are ordered by their UUIDv7 ids, the order in which they were opened. A derived id would break that order, and an `opened_at` column would need a migration. A retry after its key was given back still opens a second, empty account.

## Alternatives considered

- **Store the key on the operation** (a column with a unique index on transfers and on journal entries): the id stays UUIDv7. But it needs a migration per table, and the key must travel into every module as a new field.
- **Never give a key back or remove it:** retries of a dead request answer 409 for ever, and the keys table grows without limit.
- **Answer a different body under a forgotten key with the existing operation:** the client would believe a transfer it did not ask for was made.
- **Bind account opening too:** the same pattern, at the cost of the account order.
- **UUIDv5:** derived as well, but from SHA-1.

## Consequences

- A retry of a transfer or a deposit moves the money once, whenever it comes: 1 second later, after the filter's stored response, or days later. An end-to-end test lets a request die after posting, gives its key back with the real cleanup job, and retries: one transfer, `Completed`, the money moved once.
- **Transfers created through the API have UUIDv8 ids,** not UUIDv7 as [ADR 0008](0008-identifiers.md) says. Their ids no longer grow with time: inserts land at random places in the primary key's B-tree, which is slightly more expensive. No code orders transfers by id; recovery uses `created_at`. Deposits keep UUIDv7 journal entry ids; only their idempotency key is derived.
- **Known limitations:**
  - **Opening an account is not bound** (above).
  - **A deposit retried after its key is gone answers with today's balance,** not the first response, which left with the key. The money is paid in once.
  - **A transfer set aside by the recovery job** ([ADR 0035](0035-set-aside-what-keeps-failing.md)) is tried once more by a client's retry. The Ledger still posts once.
  - **Two inserts with the same id at the same time** need a request that runs longer than 10 minutes and a retry that arrives just then, after its key was given back. The primary key refuses the second; the money moves once, but that request gets a 500.
  - **After the key is gone, only the fields that decide the money are compared** (user, accounts, amount, currency), not the body's bytes. Today the body has no other field.
  - Two tellers sending the same deposit with the same key still pay it in twice: the user is part of the id ([ADR 0020](0020-idempotency-keys-per-user.md)).
