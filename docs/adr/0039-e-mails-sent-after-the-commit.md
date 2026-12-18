# 0039. Send e-mails after the commit, from a delivery worker

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The Notifications handler sent each notification inside the transaction that stored it ([ADR 0025](0025-notifications-module-fed-by-events.md)). The sender only wrote a log line, so it did no harm. With real e-mail it would:

- **An e-mail cannot be taken back.** If the commit failed after sending, the customer had the e-mail and the bank had no record of it.
- **A slow or closed mail server would stop the queue.** After five failures the event went to the dead letter queue, and the notification was not stored at all: the customer could not even read it in the application.

Sending an e-mail is a side effect outside the database, the same problem the outbox solved for the broker ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md)).

## Decision

**The handler stores the notification and sends nothing.** The notification and the inbox row commit together, as before.

**A delivery worker sends what is stored.** Every 2 seconds (`NotificationDelivery:Interval`) it takes up to 50 notifications (`BatchSize`), each in a transaction of its own:

- The row is locked with `FOR UPDATE SKIP LOCKED`, so a second instance takes the next one.
- The e-mail goes out over SMTP with MailKit, then the row is marked delivered and committed. The mark is saved even while the application stops: the e-mail has gone, and leaving without the mark sends it again.
- One notification per transaction, not the batch: a crash then repeats at most one e-mail, not fifty. The SMTP connection is shared by the round.
- The state of the delivery lives on `Notification` (`DeliveredAt`, `DeliveryAttempts`, `NextDeliveryAt`, `DeliveryError`, set aside), not in shadow columns: "did it arrive?" is the notification's own question, and its rules are unit tested.
- The migration marks every existing notification as delivered. Without that line the first run would have e-mailed every customer their whole history.

**Whose fault is it?** decides whether an attempt is counted, as for the outbox ([ADR 0035](0035-set-aside-what-keeps-failing.md)):

| Failure | Example | What happens |
|---|---|---|
| Nothing can be sent (`DeliveryUnavailableException`) | Server down, sign-in refused, sender refused, 421 | No attempt is counted. The round stops; everyone waits |
| This e-mail cannot be sent | 550 unknown address, 554, the connection drops during this e-mail | An attempt is counted. It waits 1, 2, 4, 8 minutes (`RetryDelay`); the others go on. The fifth failure sets it aside |

- A connection that drops in the middle of an e-mail is counted: the e-mail may be the cause. If the server really went away, the next connection fails and stops the round, so an outage costs one attempt, not one per notification.
- The first wait is a minute, not 5 seconds: many servers refuse an unknown sender once and ask it to come back later (greylisting).
- Only a code is kept as the error (`RecipientNotAccepted 550`). The server's text often repeats the address.

**The e-mail itself:**

- `Message-ID` is made from the notification's id, so a repeated e-mail can be recognised.
- The subject has no amount and no account: a locked phone shows it to anyone.
- STARTTLS is the default and **required**. "Use it if offered" lets someone in between hide the offer and read everything.
- `Smtp:Host` is required outside Development. Locally and in tests the server is Mailpit, which keeps every e-mail and sends none on.

**Sending back:** `Banking.Ops notifications release` gives set-aside notifications back to the worker, with their attempts from zero. Metrics: `banking.notifications.delivered`, `failed`, `set_aside` and `oldest_waiting_age`. The last one is the only sign of an outage, since an outage counts no failure.

## Alternatives considered

- **Keep sending in the handler** (as before): the two problems above.
- **A batch in one transaction** (as first planned): a crash repeats every e-mail of the batch.
- **Count every failure:** a 20-minute mail outage sets every notification aside.
- **`System.Net.Mail.SmtpClient`:** Microsoft does not recommend it for new code.

## Consequences

- An e-mail is sent only for a notification that is stored. A mail outage delays e-mails and nothing else: consumers keep consuming, customers keep reading their notifications.
- [ADR 0025](0025-notifications-module-fed-by-events.md)'s two limitations, "sent before the commit" and "nothing is really sent", are closed.
- **Known limitations:**
  - **At least once.** A crash after sending and before marking sends the e-mail twice, with the same `Message-ID`. Not every mailbox hides the second.
  - **"Delivered" means the server took it.** Bounces that come back later are not followed.
  - The row stays locked and a database connection open while the e-mail is sent. `Smtp:Timeout` (10 seconds a step) limits it. At higher volume, "lease, then send" would release the row first.
  - A server that reports its own temporary trouble as a recipient error (a long 451) sets notifications aside after about 15 minutes; they are released with the tool.
