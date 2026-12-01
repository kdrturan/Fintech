# 0027. Audit hash chain: a keyed hash per record, with the key outside the database

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

The triggers of [ADR 0026](0026-audit-log-fed-by-events.md) stop mistakes, not intent: the owner of the table can switch them off, change a record, and switch them on again (measured). A deleted or altered record must at least be noticed.

A chain of plain hashes, each record covering the hash of the one before, is the usual answer. But whoever can change a row can also compute new SHA-256 hashes for it and for every row after it, and the chain looks whole again.

## Decision

- **Each record carries `previous_hash` and `hash`.** `hash` is **HMAC-SHA256** under a key, over:
  1. A label, `banking.audit.v1`. A future layout uses a new label, so old and new hashes cannot be mistaken for each other.
  2. The previous record's hash. The first record links to 32 zero bytes.
  3. Every field: message id, event type, `occurred_at` (milliseconds), actor, user, subject and payload.
- **Every field is written so that no two records give the same bytes:**
  - A presence byte, so a missing value never reads as an empty one, and a missing actor with a user never reads like an actor with a missing user.
  - A 4-byte length before every text, so a character cannot move from one field to the next. A marker byte alone is not enough, because the text itself can contain it (measured: a test with a marker but no length passed until the text contained the marker byte).
- **The key is not in the database.** It is configuration (`AuditChain:Key`, at least 32 bytes, base64), kept with user-secrets like the token signing key ([ADR 0018](0018-access-and-refresh-tokens.md)). The application does not start without a valid one. Whoever owns the database can change a record but cannot make its hash. A test rewrites a record and re-links the rest of the chain:
  - With a key of its own: the verification finds the record.
  - With the application's key: it finds nothing. The key is what protects the chain.
- **One writer at a time.** Before reading the last hash, the writer takes `pg_advisory_xact_lock` on a fixed number, held until its commit:
  - Two writers that read the same last record would fork the chain. A test with 25 concurrent writers forks it without the lock.
  - With the lock the positions are also in commit order, so the verification's keyset reading never passes a record that commits later with a smaller number.
  - An advisory lock needs no table privilege. `LOCK TABLE` or `SELECT ... FOR UPDATE` would need `UPDATE` on the table, which the application's future role will not have.
- **A unique index on `previous_hash`** refuses a fork even if the lock were missing.
- **`payload` becomes `json`, not `jsonb`.** The hash is made from the text as it came; jsonb gives back its own spelling of it (spacing, key order), and the hash would no longer match. Measured: with jsonb, records written straight to Audit failed verification. `json` keeps the text byte for byte and still supports `->>`.
- **Records written before the chain existed have no hash.** They are counted as unsealed at the start of the chain. An unsealed record after the first sealed one is a break: someone inserted it past the application.
- **A verification job** runs when the application starts and every hour:
  - It reads the chain in batches of 1000, in order, recomputes every hash and stops at the first record that is not intact:
    - **Broken:** it names a different predecessor. A record before it was removed, or this one was moved or inserted.
    - **Altered:** it does not match its own hash. It was changed, or hashed with another key.
    - **Unsealed:** it has no hash.
  - A break is logged as critical.
  - A whole chain is logged with its last position and hash. That line, kept outside the database, is what to compare with if records go missing from the end.

## Alternatives considered

- **Plain SHA-256:** detects careless changes only. Rejected for the reason above.
- **HMAC-SHA512:** no practical gain in security; twice the bytes per record and in the index. SHA-512 is used where slowness helps, for passwords ([ADR 0017](0017-identity-with-aspnet-core-identity-and-own-jwts.md)).
- **Digital signatures (a private key signs, anyone with the public key verifies):** auditors could verify without the secret. Heavier, and the same key-custody question remains. Worth it once verification moves outside the bank.
- **Computing the hash in a database trigger:** the application could not forget it. But the key would have to be in the database, which is exactly what the chain must not depend on.
- **Hashing `jsonb::text`:** keeps jsonb, but ties the chain to PostgreSQL's spelling of jsonb, which is not promised to stay the same across versions.
- **Backfilling hashes for older records in the migration:** impossible without the key, which a migration does not have.

## Consequences

- Changing, removing or inserting a record cannot go unnoticed by anyone who lacks the key.
- Audit writes are serialized across all instances; one Audit consumer per instance writes one record at a time.
- All instances must use the same key. A test factory that made a new key per host found exactly this: records written by one host read as altered to another.
- **Known limitations:**
  - **Whoever has the key and the database can rewrite the chain.** A compromised application server has both. In production the key belongs in an HSM or KMS that signs without revealing it.
  - **Records removed from the end are not visible in the chain:** no later record names them. The last hash in the logs shows it. The real fix is to write the last hash regularly to an external, unchangeable store (WORM storage, a timestamping authority).
  - **No key rotation:** a record does not say which key sealed it. Changing the key makes every earlier record read as altered. A `key_id` column would allow it.
  - **Every run reads the whole chain:** the cost grows with the log.
  - **Only the first break is reported.**
  - **`recorded_at` is not covered by the hash.**
  - The verification job's loop is not tested; its logic is.
