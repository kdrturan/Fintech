# 0040. Ask Identity for the e-mail address when sending, never carry it in an event

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

To send an e-mail ([ADR 0039](0039-e-mails-sent-after-the-commit.md)) Notifications needs the customer's address. Its events carry only `UserId` or `OwnerId`, on purpose ([ADR 0024](0024-what-modules-announce.md)): the Audit module writes every event into a hash chain that can never be changed ([ADR 0026](0026-audit-log-fed-by-events.md), [ADR 0027](0027-audit-hash-chain-with-a-key-outside-the-database.md)). An address in an event would stay there for ever, and in the broker and the outbox, against a customer's right to have personal data erased (KVKK).

## Decision

**When it sends, the delivery worker asks Identity:** `GET /internal/users/{id}/contact` returns `{ "email": ... }`.

- The worker asks as itself, with a service token ([ADR 0041](0041-services-sign-in-as-themselves.md)).
- **Nothing is cached.** The address lives in one place, and a changed address is used by the next e-mail.
- The endpoint is outside the rate limits (`[DisableRateLimiting]`): a campaign day means thousands of e-mails, and every one asks. Without a valid service token it answers 401.
- A customer cannot read their own address through it, even with their own token. It is for services; people use `GET /me`.

**Identity's answers become delivery failures**, in the same two kinds:

| Answer | Kind |
|---|---|
| Cannot connect, slower than 5 seconds (`IdentityClient:Timeout`), 500, 403, an unreadable body, our own secret refused | Unavailable: no attempt is counted, everyone waits |
| 401 for the address | A new token, and **one** more try. A second 401 is unavailable |
| 404, no such user | `RecipientUnknown 404`: counted, set aside after 5 |

The one retry covers a rotation that removed the key our token was signed with ([ADR 0038](0038-signing-keys-published-with-key-ids.md)). A second refusal says the problem is not the token.

**Inside the monolith, too, the question went over HTTP**, to the same process. That was a network round trip for nothing while it lasted; the day Notifications moved to its own process ([ADR 0042](0042-notifications-as-a-service-of-its-own.md)), only `IdentityClient:BaseUrl` changed. Change first, then move.

## Alternatives considered

- **The event carries the address** and Notifications keeps a copy: no synchronous dependency, but the address enters the audit chain, the broker and the outbox, and cannot be erased. Not acceptable in a bank.
- **No e-mail, notifications in the application only:** least work, and [ADR 0025](0025-notifications-module-fed-by-events.md)'s "nothing is sent" stays half open.
- **Crypto-shredding:** the address in the event, encrypted with a key per customer; erasing means deleting the key. It solves the first alternative's problem and is kept for later.

## Consequences

- An address exists only in Identity. Erasing it there erases it everywhere.
- Delivery depends on Identity. While the bank is down the e-mail waits and no attempt is counted; customers still read their notifications ([ADR 0042](0042-notifications-as-a-service-of-its-own.md)).
- **Known limitations:**
  - **One request to Identity per e-mail.** At higher volume a batch question (50 ids at once) would be added.
