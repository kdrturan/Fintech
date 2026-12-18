# 0025. Notifications: a module that learns everything from events

- **Status:** Accepted. Amended by [ADR 0039](0039-e-mails-sent-after-the-commit.md): e-mails are sent after the commit, by a delivery worker. Amended by [ADR 0042](0042-notifications-as-a-service-of-its-own.md): the module runs as a service of its own.
- **Date:** 2026-12-01

## Context

Customers should hear when money arrives or leaves, when a transfer they asked for fails, and when Identity closes one of their sessions for safety. The first idea, a call to a notification service at the end of the transfer handler, would make a transfer fail when the SMS provider is down, and would make Transfers know every module that wants to hear about it.

Notifications is also the module that phase 6 moves into a service of its own. It must not need anything from another module at run time.

## Decision

- **A new module, `notifications` schema**, with Domain, Application, Infrastructure and Presentation projects. It has no Contracts project: nothing calls it, and it announces nothing.
- **It listens to four event types** ([ADR 0024](0024-what-modules-announce.md)) through its own queue ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)):

  | Event | Text (Turkish, to the owner of the account or the user) |
  |---|---|
  | `account_credited` | "1234 ile biten hesabınıza 250,00 TRY geldi." |
  | `account_debited` | "1234 ile biten hesabınızdan 30,00 TRY çıktı." |
  | `transfer_failed` | "30,00 TRY tutarındaki transferiniz gerçekleşmedi: …" with the reason in words |
  | `session_revoked_for_reuse` | "Güvenlik nedeniyle bir oturumunuz kapatıldı. …" |

- **It never asks another module.** Everything a text needs is in the event: the owner, the amount, the currency.
- **KVKK, in the text:**
  - Only the last four characters of the account id.
  - No name of the other party: Notifications does not know it.
  - No e-mail address copied into the module.
- **Amounts are formatted by hand for Turkish** (`250,00`, `1.234,56`), with the currency's own number of decimals. They do not depend on the server's culture.
- **Every notification is stored** in `notifications.notifications`, with the id of the message it came from. The inbox makes one message one notification, however often it is delivered. Sending goes through `INotificationSender`. Today's implementation only logs that a notification was sent, without its text; a real SMS or e-mail provider is later work.
- **`GET /notifications?limit=20&after=<cursor>`** lists the caller's own notifications, newest first, in keyset pages as in [ADR 0021](0021-account-history-with-keyset-pages.md):
  - The order is a `position` column, numbered by the database (`GENERATED ALWAYS AS IDENTITY`), with an index on `(user_id, position)`.
  - The user comes from the token, never from the request.
- **A message that cannot become a notification** (no owner, a contract that does not fit) goes to the dead letter queue at once.

## Alternatives considered

- **Calling a notification service from each handler:** synchronous, and the sender's failure becomes the transfer's failure.
- **Ordering by the Guid id:** UUIDv7 ids are ordered by time too, and would have worked. `position` was chosen to match the Ledger's postings and to keep the newest on top even when several instances' clocks differ.
- **Keeping a copy of every account's owner from `AccountOpened`**, so that the events could stay smaller: a second source of truth that can drift. The owner in the event is enough.
- **Templates and user preferences** (channels, quiet hours): not needed for one channel that only logs.

## Consequences

- A transfer's outcome no longer depends on whether a customer can be notified. A failing Notifications module leaves its messages in its dead letter queue and holds up nobody else.
- The module can leave the process in phase 6 without changing its code: its only inputs are events from the broker and its own database.
- **Known limitations:**
  - **The notification is sent before the commit.** If the commit fails, the message comes back and the customer may be told twice, never not at all. With a real provider the sending will move after the commit, into a job that reads the stored rows. *Closed in phase 6:* exactly that ([ADR 0039](0039-e-mails-sent-after-the-commit.md)).
  - **Nothing is really sent yet** (no SMS, no e-mail, no push). *Closed in phase 6* for e-mail, sent over SMTP to the address Identity gives ([ADR 0039](0039-e-mails-sent-after-the-commit.md), [ADR 0040](0040-the-address-is-asked-for-when-sending.md)). SMS and push are still not sent.
  - **A notification in the dead letter queue is not told** until someone sends the message back ([ADR 0023](0023-rabbitmq-topology-and-idempotent-consumers.md)).
  - Reading a notification does not mark it read; there is no unread count.
