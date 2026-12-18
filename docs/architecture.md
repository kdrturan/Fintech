# Architecture

The bank as it runs at the end of phase 6, drawn with the [C4 model](https://c4model.com): first the bank and who uses it, then the processes and stores inside it. Two sequences follow what the boxes do not show: how a transfer's money and messages move, and how Notifications left the monolith without losing a message.

The diagrams are Mermaid, so GitHub draws them and a change to them reads as a diff. They use Mermaid's flowcharts, not its C4 diagrams: those place every box on a fixed grid, and their arrows run across each other. The notation is still C4's: every box says what it is, in brackets, and every arrow what it carries.

## 1. System context

Who uses the bank, and what it depends on.

```mermaid
flowchart TB
    customer["<b>Customer</b><br/><i>[Person]</i><br/>Holds accounts, moves money,<br/>reads what happened to it"]
    teller["<b>Teller</b><br/><i>[Person]</i><br/>Pays cash into<br/>a customer's account"]
    operator["<b>Operator</b><br/><i>[Person]</i><br/>Answers alarms,<br/>sends set-aside work back"]

    bank["<b>Banking</b><br/><i>[Software system]</i><br/>Accounts on a double-entry ledger, transfers,<br/>an audit log nobody can change unseen,<br/>notifications by e-mail"]

    mail["<b>E-mail server</b><br/><i>[External system]</i><br/>Delivers to the customer's inbox"]

    customer -- "Signs in, moves money<br/><i>[HTTPS, JSON]</i>" --> bank
    teller -- "Pays cash in<br/><i>[HTTPS, JSON]</i>" --> bank
    operator -- "Alarms, logs, traces,<br/>operator commands" --> bank
    bank -- "Sends e-mails<br/><i>[SMTP]</i>" --> mail
    mail -. "Delivers" .-> customer

    classDef person fill:#08427b,stroke:#052e56,color:#fff
    classDef system fill:#1168bd,stroke:#0b4884,color:#fff
    classDef external fill:#999,stroke:#6b6b6b,color:#fff
    class customer,teller,operator person
    class bank system
    class mail external
```

There is no card network, central bank or other bank: money moves only between this bank's accounts. A teller is a user with the `teller` role, not a system of its own.

## 2. Containers

The processes and stores inside the bank. A container here is anything that runs or keeps data on its own, whether or not it runs in Docker.

```mermaid
flowchart TB
    customer["<b>Customer, teller</b><br/><i>[Person]</i>"]
    mail["<b>E-mail server</b><br/><i>[External system]</i>"]

    subgraph banking ["Banking [Software system]"]
        gateway["<b>Gateway</b><br/><i>[Container: ASP.NET Core, YARP]</i><br/>The only door; /internal<br/>goes nowhere"]
        api["<b>Banking.Api</b><br/><i>[Container: ASP.NET Core]</i><br/>Identity, Ledger, Transfers, Audit.<br/>Issues tokens, publishes their keys;<br/>relays, recovery, reconciliation"]
        notifications["<b>Notifications service</b><br/><i>[Container: ASP.NET Core]</i><br/>Turns events into e-mails"]
        bankdb[("<b>banking</b><br/><i>[Database: PostgreSQL 18]</i><br/>A schema per module")]
        broker[["<b>RabbitMQ 4</b><br/><i>[Message broker]</i><br/>Exchange banking.events,<br/>a queue per consumer"]]
        valkey[("<b>Valkey 9</b><br/><i>[Key-value store]</i><br/>Rate limit counters")]
        notificationsdb[("<b>banking_notifications</b><br/><i>[Database: PostgreSQL 18]</i>")]
    end

    customer -- "HTTPS, JSON" --> gateway
    gateway -- "/auth /me /accounts /transfers<br/><i>[HTTP]</i>" --> api
    gateway -- "/notifications<br/><i>[HTTP]</i>" --> notifications
    notifications -- "Signing keys,<br/>a service token,<br/>e-mail addresses<br/><i>[HTTP]</i>" --> api
    api -- "<i>[SQL]</i>" --> bankdb
    api -- "Publishes; Audit takes all<br/><i>[AMQP]</i>" --> broker
    api -- "Counts" --> valkey
    notifications -- "Takes four event types<br/><i>[AMQP]</i>" --> broker
    notifications -- "Counts" --> valkey
    notifications -- "<i>[SQL]</i>" --> notificationsdb
    notifications -- "<i>[SMTP]</i>" --> mail

    classDef person fill:#08427b,stroke:#052e56,color:#fff
    classDef container fill:#438dd5,stroke:#2e6295,color:#fff
    classDef external fill:#999,stroke:#6b6b6b,color:#fff
    class customer person
    class gateway,api,notifications,bankdb,notificationsdb,broker,valkey container
    class mail external
```

| Container | Instances | Why it is separate |
|---|---|---|
| Gateway | one or more | One address for clients. It is not in the network of the databases, and the services behind it have no port of their own ([deployment.md](deployment.md)) |
| Banking.Api | one or more | Four modules that share a process, not tables: a module reads another's data only through its contract |
| Notifications service | one or more | Left the monolith in phase 6 ([section 4](#4-moving-notifications-without-losing-a-message)). It knows the bank only by its events and by two HTTP calls |
| `banking` | one | Each module has its schema and the application connects as `banking_app`, which can work with rows but not change a table |
| `banking_notifications` | one | The service's own; the bank's roles cannot reach it |
| RabbitMQ | one | Each consumer has a quorum queue and a dead letter queue. An event nobody is bound to ends in `banking.events.unrouted` |
| Valkey | one | A customer's limit is one limit, whichever instance answers |
| Banking.Ops (not drawn) | now and then | Runs and ends: migrations as the owner, sending dead letters and set-aside work back. It holds the owners' passwords, which the applications never see |

The applications keep no state of their own, so a second instance needs no change; the jobs that must run once at a time (relays, recovery, reconciliation, delivery) take a PostgreSQL lock or a row lock.

Events between the modules:

| Event | Written by | Taken by |
|---|---|---|
| `identity.user_registered`, `identity.signed_in`, `identity.sign_in_failed` | Identity | Audit |
| `identity.session_revoked_for_reuse` | Identity | Audit, Notifications |
| `ledger.account_opened`, `ledger.cash_deposited` | Ledger | Audit |
| `ledger.account_debited`, `ledger.account_credited` | Ledger | Audit, Notifications |
| `transfers.transfer_completed` | Transfers | Audit |
| `transfers.transfer_failed` | Transfers | Audit, Notifications |

### Telemetry and alarms

The same containers again, now with what watches them.

```mermaid
flowchart LR
    subgraph apps ["Gateway, Banking.Api, Notifications service"]
        sdk["OpenTelemetry SDK<br/><i>[in every process]</i>"]
    end

    collector["<b>OpenTelemetry Collector</b><br/><i>[Container]</i><br/>The one address<br/>an application knows"]
    dashboard["<b>Aspire Dashboard</b><br/><i>[Container]</i><br/>Logs, traces, metrics<br/>on one screen"]
    prometheus["<b>Prometheus</b><br/><i>[Container]</i><br/>Keeps metrics,<br/>evaluates 19 alarms"]
    broker[["<b>RabbitMQ</b>"]]
    operator["<b>Operator</b><br/><i>[Person]</i>"]

    sdk -- "Logs, traces, metrics<br/><i>[OTLP, gRPC]</i>" --> collector
    collector -- "Everything<br/><i>[OTLP]</i>" --> dashboard
    collector -- "Metrics<br/><i>[OTLP, HTTP]</i>" --> prometheus
    prometheus -- "Asks for queue depths<br/><i>[HTTP, every 30 s]</i>" --> broker
    operator -- "Looks" --> dashboard
    operator -- "Alarms" --> prometheus

    classDef person fill:#08427b,stroke:#052e56,color:#fff
    classDef container fill:#438dd5,stroke:#2e6295,color:#fff
    class operator person
    class collector,dashboard,prometheus,broker container
```

An application that cannot reach the collector goes on without it. The alarms and what to do about each are in [alerts.md](alerts.md); nobody is told yet, since that needs Alertmanager and somebody on call.

## 3. A transfer, from request to e-mail

One customer moves money to another. Three transactions answer the customer; everything else happens later, through the outboxes and the broker.

### The request

```mermaid
sequenceDiagram
    autonumber
    actor customer as Customer
    participant gateway as Gateway
    participant transfers as Transfers
    participant ledger as Ledger
    participant bankdb as PostgreSQL<br/>banking

    customer->>gateway: POST /transfers<br/>Idempotency-Key
    gateway->>transfers: the same request,<br/>a trace of its own
    transfers->>bankdb: transaction 1:<br/>the transfer, Pending
    transfers->>ledger: TransferAsync<br/>(same process)
    ledger->>bankdb: transaction 2:<br/>journal entry, balances,<br/>two events into its outbox
    ledger-->>transfers: posted
    transfers->>bankdb: transaction 3:<br/>Completed, an event<br/>into its outbox
    transfers-->>gateway: 201 Created
    gateway-->>customer: 201 Created
```

Transfers and Ledger are modules of Banking.Api: the call between them is a method, and each writes in a transaction of its own. Should the process die after transaction 1, the recovery job finishes the transfer; the Ledger posts it once, whoever asks. A transfer the Ledger refuses ends Failed in transaction 3.

### After the response

```mermaid
sequenceDiagram
    autonumber
    participant relay as Outbox relay<br/>(Banking.Api)
    participant broker as RabbitMQ
    participant notifications as Notifications<br/>service
    participant notificationsdb as PostgreSQL<br/>notifications
    participant identity as Identity<br/>(Banking.Api)
    participant mail as E-mail<br/>server

    relay->>broker: account_debited
    broker-->>relay: confirmed
    Note over relay: then marks<br/>the row sent
    broker->>notifications: from banking.events<br/>.notifications
    notifications->>notificationsdb: one transaction:<br/>notification, inbox row
    notifications-->>broker: ack
    notifications->>identity: a service token<br/>(client_credentials)
    notifications->>identity: GET /internal/users/<br/>{id}/contact
    identity-->>notifications: the address
    notifications->>mail: the e-mail
    notifications->>notificationsdb: marked delivered
```

Each step can fail on its own, and what fails waits instead of disappearing:

| Fails | What happens |
|---|---|
| The broker is down (1) | The rows wait in the outbox; the relay tries again next round |
| The relay dies between 2 and marking | The event goes out again; the inbox row (4) makes the second one do nothing |
| Handling fails (4) | The broker delivers it again; after five tries it goes to the dead letter queue |
| Identity or the e-mail server is down (6-9) | The notification waits, longer each time, then is set aside for a person. A crash after 9 and before 10 sends the e-mail again: at least once |

The same happens to `account_credited`, for the other customer, and Audit takes all three events from a queue of its own. The service keeps its token until it nearly expires, so most e-mails cost one call to Identity.

## 4. Moving Notifications without losing a message

How Notifications left `Banking.Api` in a bank that already had notifications ([move-notifications.md](move-notifications.md)). It works because the queue does not belong to a process: it stays bound to the events while nobody reads it.

```mermaid
sequenceDiagram
    autonumber
    actor operator as Operator
    participant old as Banking.Api<br/>old, with<br/>Notifications
    participant new as Banking.Api<br/>new, without
    participant broker as RabbitMQ<br/>queue of<br/>Notifications
    participant bankdb as banking<br/>schema<br/>notifications
    participant notificationsdb as banking_<br/>notifications
    participant service as Notifications<br/>service

    operator->>notificationsdb: database, roles
    operator->>old: stop, every instance
    operator->>new: start
    Note over broker: nobody reads,<br/>events wait
    bankdb->>notificationsdb: copy rows, inbox,<br/>migration history<br/>(one transaction)
    operator->>operator: counts equal?
    operator->>service: start
    broker->>service: everything that waited
    Note over broker,service: handled before? the copied<br/>inbox says so: told once
    operator->>bankdb: DROP SCHEMA,<br/>once content
```

Before step 6 the way back is to start the old API again: its schema is untouched and the queue has kept everything. After it, fix forward. `MoveNotificationsTests` runs these steps against a real PostgreSQL and RabbitMQ.
