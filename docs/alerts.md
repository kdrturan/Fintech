# Alarms: what they mean, and what to do first

Prometheus evaluates these every 30 seconds ([rules.yml](../deploy/prometheus/rules.yml)) and shows them on its Alerts page: `http://localhost:9090/alerts` in development, `http://localhost:9091/alerts` with [deploy/compose.yml](../deploy/compose.yml). What each one does over time is tested ([rules.test.yml](../deploy/prometheus/rules.test.yml)).

| Severity | Means |
|---|---|
| `critical` | Now, also at night: money or the audit log is in doubt, or customers cannot use the bank |
| `warning` | Today: something waits, and nothing is lost yet |

**Nobody is told yet.** Prometheus decides that an alarm is on; sending it to a person is Alertmanager's work, and whom, by which road and at what hour is for the bank's organisation to decide. Until then somebody has to look at the page. Two things belong to that step:

- **Alertmanager**, with a route per `severity`: `critical` to whoever is on call, `warning` to a channel read in office hours.
- **A watch over the watcher.** If Prometheus itself stops, every alarm is silent. The usual answer is an alarm that is always on, sent to a service outside that speaks up when it stops hearing it.

**"No value" is not "all is well".** A process that died shows no bad number, it shows none. That is why some alarms below go off when a metric is missing ([ADR 0031](adr/0031-what-the-bank-measures.md)).

## Money

### LedgerDoesNotAgree

**critical.** The last reconciliation found balances that are not the sum of their postings, entries that do not balance, or books that do not. Nothing was corrected, on purpose ([ADR 0036](adr/0036-daily-ledger-reconciliation.md)).

1. Read what it found: `SELECT * FROM ledger.reconciliation_differences WHERE run_id = (SELECT id FROM ledger.reconciliation_runs ORDER BY business_date DESC LIMIT 1);`
2. Compare the account's balance with its postings, and look for who changed it: the application cannot change a posting, so think of SQL run by hand or a bug in the version deployed last.
3. Correct it with a journal entry, never with an `UPDATE`. The alarm ends with the next night's run.

### LedgerNotReconciled

**warning.** The last run finished more than 26 hours ago; it is due every night at 02:00 Turkish time. Look for "A ledger reconciliation run failed" in the API's log. The job tries again every minute, so a repaired cause ends the alarm by itself. A whole day missed is not made up for.

### LedgerNeverReconciled

**warning.** For 3 hours no instance has known of any run. Either none ever finished (as above), or `Reconciliation:Enabled` is off, or the API does not report ([ProcessNotReporting](#processnotreporting)).

### TransferSetAside

**critical.** The recovery job failed five times to finish a transfer that a crash had interrupted. It is still `Pending`, and the customer does not know whether their money moved.

1. Find it and the reason: `SELECT id, recovery_error FROM transfers.transfers WHERE recovery_set_aside_at IS NOT NULL;`
2. Whether the money moved is in the Ledger: a journal entry with the transfer's id as its idempotency key.
3. Repair the cause, then give it back (README, [When a message cannot get through](../README.md#when-a-message-cannot-get-through)). Trying again is safe: the Ledger posts one key once.

## Audit

### AuditChainBroken

**critical.** A record was changed, removed or added past the application. Treat it as an incident: somebody had the rights of the owner or of a superuser. Change nothing in the database, take a backup of it as it is, and read in the API's log at which record the chain breaks. Compare with the last backup. It also goes off if `AuditChain:Key` was changed ([ADR 0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md)).

### AuditChainNotVerified

**warning.** The hourly verification has not finished for 3 hours, so nobody knows. The API's log says why.

## Messages

### EventsNotLeaving

**warning.** An event has waited more than 5 minutes in a module's outbox. Money moves; customers are not told and the audit log falls behind. Usually the broker ([BrokerUnreachable](#brokerunreachable)); otherwise the relay's errors in the log. Nothing is lost.

### EventSetAside

**warning.** The broker was reached and refused an event five times. Read `last_error` in the module's `outbox` table, repair it, then `banking-ops outbox release <module>`.

### DeadLettersWaiting

**warning.** A consumer gave up on a message. The consumer's log has the exception. Repair it, then `banking-ops dead-letters replay <consumer>`. **Within 14 days**: after that the broker removes it. The alarm ends when the queue is empty.

### EventsNobodyReceived

**warning.** An event had no queue to go to and waits in `banking.events.unrouted`. A consumer has never been started on this broker, or the broker lost its queues. Start the consumers; what waits there has to be moved by hand.

### NotificationsNotLeaving

**warning.** An e-mail has waited more than 15 minutes. The mail server is down or refuses the bank, or Identity does not give the address: the Notifications service's log says which. They go out by themselves afterwards.

### NotificationSetAside

**warning.** The mail server refused an e-mail five times, often because the address does not exist. `SELECT id, delivery_error FROM notifications.notifications WHERE delivery_set_aside_at IS NOT NULL;` in `banking_notifications`, then `banking-ops notifications release`, or leave it.

## Platform

### ProcessNotReporting

**critical.** No instance of a process has sent a metric for about 7 minutes. It is down, or its telemetry does not arrive (the collector, the network). Try `/health/live` to tell the two apart. In the second case the bank works, but no other alarm on this page can be believed.

### NotReady

**critical.** An instance takes no requests: it cannot reach PostgreSQL or, for Notifications, has never read the API's public keys. Do not restart it, it recovers by itself ([deployment.md](deployment.md#health)). Look at what it cannot reach.

### NobodyCanSignIn

**critical.** Valkey cannot be reached. Sign-in is refused without it, on purpose ([ADR 0032](adr/0032-rate-limits-counted-in-valkey.md)); customers already signed in go on. Restart Valkey: it holds nothing that could be lost.

### BrokerUnreachable

**warning.** RabbitMQ cannot be reached. Events wait in the outbox and go out when it is back. Do not close the bank for it.

### RateLimitsNotChecked

**warning.** For 5 minutes requests have been let through uncounted. The same cause as [NobodyCanSignIn](#nobodycansignin), seen from the other side: if this one is on alone, Valkey answers, but too slowly.

### BrokerNotMeasured

**warning.** Prometheus cannot read the broker's queues, so [DeadLettersWaiting](#deadletterswaiting) and [EventsNobodyReceived](#eventsnobodyreceived) are blind. If the broker itself works, look at its plugin `rabbitmq_prometheus` and port 15692.

### ManyServerErrors

**critical.** More than one request in twenty fails with a 5xx, for 5 minutes. A customer's own mistake (4xx) does not count. Filter the traces by error, and ask what was deployed last.
