# 0024. Events: the Ledger announces every change to a customer account

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

A transfer concerns two customers: the sender and the recipient. Transfers knows only the sender (`RequestedBy`). Who owns the destination account is known to the Ledger. A cash deposit never goes through Transfers at all, and phase 3 left one question open: which teller paid the cash in ([ADR 0019](0019-authorization-roles-and-account-ownership.md))?

Listeners should not have to ask another module to understand an event. Notifications is to become a separate service in phase 6, where every question would be a network call that can fail.

## Decision

**The Ledger announces each change to a customer account**, in the transaction that posts it:

| Event | When | Carries |
|---|---|---|
| `ledger.account_opened.v1` | a customer account is opened | account, owner, currency |
| `ledger.account_credited.v1` / `ledger.account_debited.v1` | one per posting on a customer account | journal entry, operation id (the idempotency key: for a transfer, the transfer's id), account, **owner**, amount, currency |
| `ledger.cash_deposited.v1` | a teller pays cash in | as above, plus the **teller's id** |

- **Each event carries what a listener needs** (event-carried state transfer): the owner travels with the credit, so Notifications knows whom to tell without asking anyone.
- **The bank's own accounts** (cash, for example) are never announced.
- **A replay announces nothing.** When a post is repeated with the same key ([ADR 0012](0012-idempotency.md)), the Ledger returns the original entry and writes nothing, events included. The recovery job ([ADR 0014](0014-synchronous-transfers-and-recovery.md)) can therefore finish a transfer without the customer hearing of it twice. A test crashes a transfer after the posting and follows it to both customers' notifications.
- **The teller's id** travels from the token through `DepositCommand` into `CashDeposited`. This closes the question phase 3 left open.

**Transfers announces its outcomes:** `transfers.transfer_completed.v1` and `transfers.transfer_failed.v1`, with who asked for it, both accounts, the amount and, for a failure, the reason. A failure moved no money, so the Ledger has nothing to say about it. Only a real transition announces: saving a transfer again announces nothing new.

**Identity announces security events:** `user_registered`, `signed_in`, `sign_in_failed` (with the reason: `auth.invalid_credentials` or `auth.locked_out`) and `session_revoked_for_reuse` ([ADR 0018](0018-access-and-refresh-tokens.md)).

- **No e-mail address in any event (KVKK):** only the user's id. A listener that needs contact details will ask for them under its own legal basis.
- **A sign-in with an unknown e-mail is not announced:** there is no user to name, and storing the address typed would mean storing personal data about someone who may not be a customer. Rate limiting handles such attempts (phase 5).

## Alternatives considered

- **Only Transfers announces (`TransferCompleted` with both accounts):** fewer events. Notifications would have to ask the Ledger who owns the destination account (a synchronous dependency, a network call after phase 6), or keep its own copy of every account's owner from `AccountOpened`. Deposits would need an event of their own anyway.
- **One event per journal entry** instead of per posting: a single event for a transfer, but every listener would have to pick out the side that concerns it, and the bank's own side would travel too.
- **Domain events through MediatR notifications, then translated:** a second event system inside each module. Phase 4 only needs integration events; nothing inside a module listens to its own events yet.

## Consequences

- One transfer produces three events (a debit, a credit, the outcome); a deposit produces two. The Ledger is more talkative, and every future way of moving money (Payments) is announced without new event types.
- Listeners never call another module. Notifications and Audit depend only on `Contracts` projects.
- Event contracts are public promises. A field cannot be removed or change meaning without a `.v2`.
- **Known limitations:**
  - A posting does not say who caused it: the credit of a deposit names no actor. The `CashDeposited` with the same operation id does. Audit records both ([ADR 0026](0026-audit-log-fed-by-events.md)).
  - **Events published before a listener existed never reach it.** Events from phase 4.2 waited in `unrouted` ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)).
