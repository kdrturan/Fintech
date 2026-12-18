# Banking

[![CI](https://github.com/kdrturan/Fintech/actions/workflows/ci.yml/badge.svg)](https://github.com/kdrturan/Fintech/actions/workflows/ci.yml)

A digital banking and wallet backend built with .NET 10, PostgreSQL and RabbitMQ, focused on the problems that make financial systems hard: **atomic money movement, a double-entry ledger, concurrency, idempotency, and reliable messaging.**

> Status: phase 6 of the [roadmap](docs/roadmap.md) is done: one module has left the monolith without losing a message. Notifications runs as a service of its own, with its own database, behind one gateway; it e-mails customers after the commit, asks Identity for the address in its own name, and checks tokens with published keys it cannot sign with. The whole bank runs in containers, raises tested alarms, and is drawn in C4 diagrams. It reports its health, logs, traces and metrics, limits callers, connects to its databases as roles that only work with rows, sets aside what keeps failing and reconciles its ledger every night (phase 5). Every change announces itself through an outbox and RabbitMQ, and a hash-chained audit log records who did what (phase 4). Customers reach only what is theirs (phase 3); money moves safely under concurrent requests, retries and crashes (phase 2).

## Architecture

A **modular monolith** and one service taken out of it. The monolith is one deployable application whose modules are isolated as if they were services: each has its own PostgreSQL schema and talks to other modules only through a `Contracts` project. That is what let **Notifications** leave in phase 6: it already learned everything from events, so only its host and its database changed ([ADR 0042](docs/adr/0042-notifications-as-a-service-of-its-own.md)). The drawing below is the short version; [docs/architecture.md](docs/architecture.md) has the C4 diagrams and follows a transfer from the request to the e-mail ([ADR 0047](docs/adr/0047-diagrams-in-mermaid-next-to-the-text.md)).

```
   customers
       | HTTP
       v
  +-----------------+   /notifications       +--------------------------------+
  | Banking.Gateway | ---------------------> | Banking.Notifications.Service  |
  +--------+--------+                        +--------------------------------+
           |  /auth  /me  /accounts  /transfers
           |
           |      +-------------------+
           +----> |    Banking.Api    |  composition root
                  +---------+---------+
                            |
         +------------------+------------------+
         v                                     v
  +--------------+   Ledger.Contracts   +--------------+
  |  Transfers   | -------------------> |    Ledger    |  the only code that
  |  (workflow)  |    Post(key, ...)    | (posting     |  changes a balance
  +--------------+                      |  engine)     |
                                        +--------------+
```

After the commit, modules announce what happened (phase 4):

```
  Ledger / Transfers / Identity
    change + event, one transaction ──► <module>.outbox
                                            │ relay: FOR UPDATE SKIP LOCKED, publisher confirms
                                            ▼
                                  banking.events (topic) ──► unrouted (nobody listens yet)
                                       │             │
                    4 event types      ▼             ▼   "#": every event
                     banking.events.notifications   banking.events.audit
                       + .dead         │             │  + .dead
                                       ▼             ▼
        Banking.Notifications.Service               Audit, in Banking.Api
          inbox ─► notifications ─► e-mail          inbox ─► audit.records
          (GET /notifications)                      (append-only, hash chain)
          database: banking_notifications           database: banking
                       │
                       └─ HTTP to Banking.Api: the public keys, its own token, e-mail addresses
```

The **Ledger** is the single place where money moves: it applies balanced journal entries atomically and idempotently ([ADR 0009](docs/adr/0009-double-entry-ledger-model.md)). Business modules such as **Transfers** (and later Payments) own workflows and ask the Ledger to post. See [ADR 0003](docs/adr/0003-modular-monolith-with-ledger-as-posting-engine.md) for the reasoning and the alternatives that were rejected.

The **Identity** module registers users and issues the tokens: short RS256 access tokens and rotating refresh tokens ([ADR 0017](docs/adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md), [ADR 0018](docs/adr/0018-access-and-refresh-tokens.md)). The other modules never call it; they read the caller's id from the token. Roles decide what a caller may do, and the Ledger checks who owns each account ([ADR 0019](docs/adr/0019-authorization-roles-and-account-ownership.md)).

Modules never call each other to learn what happened: they listen to **events** ([ADR 0024](docs/adr/0024-what-modules-announce.md)). An event is written in the same transaction as the change it announces and published by a relay ([ADR 0022](docs/adr/0022-integration-events-through-a-transactional-outbox.md)); each consumer has its own queue, an inbox that recognises a second copy, and a dead letter queue ([ADR 0023](docs/adr/0023-rabbitmq-topology-and-idempotent-consumers.md)). **Notifications** tells customers about their money ([ADR 0025](docs/adr/0025-notifications-module-fed-by-events.md)), by e-mail once the notification is stored ([ADR 0039](docs/adr/0039-e-mails-sent-after-the-commit.md)). **Audit** records every event in a table the database will not let anyone change ([ADR 0026](docs/adr/0026-audit-log-fed-by-events.md)), each record linked to the one before it by a keyed hash ([ADR 0027](docs/adr/0027-audit-hash-chain-with-a-key-outside-the-database.md)).

Running it is phase 5's subject. Readiness checks only what a request needs ([ADR 0028](docs/adr/0028-health-liveness-and-readiness.md)). Logs go through Serilog and are masked before they leave ([ADR 0029](docs/adr/0029-logs-through-serilog-masked-and-sent-over-otlp.md)). A trace follows an event across the outbox and the broker ([ADR 0030](docs/adr/0030-traces-across-the-outbox-and-the-broker.md)), and the bank measures what an operator asks first ([ADR 0031](docs/adr/0031-what-the-bank-measures.md)). Rate limits are counted in Valkey ([ADR 0032](docs/adr/0032-rate-limits-counted-in-valkey.md)). The API connects as a role that only works with rows ([ADR 0033](docs/adr/0033-an-owner-role-and-an-application-role.md)). Each module removes its own expired rows ([ADR 0034](docs/adr/0034-retention-each-module-removes-its-own-rows.md)), and what keeps failing is set aside for an operator tool ([ADR 0035](docs/adr/0035-set-aside-what-keeps-failing.md)). The ledger is reconciled every night ([ADR 0036](docs/adr/0036-daily-ledger-reconciliation.md)).

Taking a module out is phase 6's subject, and it was changed before it was moved. Identity publishes its public keys and every token names its key, so a service can check tokens without being able to make them, and a key is replaced without signing anyone out ([ADR 0038](docs/adr/0038-signing-keys-published-with-key-ids.md)). E-mails are sent after the commit by a delivery worker ([ADR 0039](docs/adr/0039-e-mails-sent-after-the-commit.md)), to an address asked from Identity at that moment and carried by no event ([ADR 0040](docs/adr/0040-the-address-is-asked-for-when-sending.md)), with a token the service gets in its own name ([ADR 0041](docs/adr/0041-services-sign-in-as-themselves.md)). Only then did Notifications move to a process and a database of its own ([ADR 0042](docs/adr/0042-notifications-as-a-service-of-its-own.md)). A gateway puts both behind one address with an allow list of paths ([ADR 0043](docs/adr/0043-one-gateway-in-front.md)). Everything runs in containers, with secrets only from outside ([ADR 0044](docs/adr/0044-containers-from-our-own-dockerfiles.md)), sends its telemetry to one collector ([ADR 0045](docs/adr/0045-a-collector-between-the-processes-and-what-reads-them.md)) and raises alarms from tested rules ([ADR 0046](docs/adr/0046-alarms-in-prometheus-tested-like-code.md)).

Module boundaries are enforced by [architecture tests](tests/Banking.ArchitectureTests) that inspect the compiled assemblies, not by convention. HTTP endpoints are controllers in a `Presentation` project per module ([ADR 0005](docs/adr/0005-use-controllers-for-http-endpoints.md), [ADR 0013](docs/adr/0013-http-api-layer.md)).

### How a transfer stays correct

| Risk | Protection |
|---|---|
| Two transfers spend the same balance | Accounts are locked with `SELECT ... FOR UPDATE` in id order ([ADR 0011](docs/adr/0011-concurrency-control.md)) |
| A double-click or a retry after a lost response | `Idempotency-Key`: the first response is stored and replayed ([ADR 0012](docs/adr/0012-idempotency.md)) |
| Someone moves money out of another customer's account | The Ledger checks that the source belongs to the requester, on every post, the recovery job's included ([ADR 0019](docs/adr/0019-authorization-roles-and-account-ownership.md)) |
| Someone sends another customer's idempotency key | Keys belong to the user who sent them ([ADR 0020](docs/adr/0020-idempotency-keys-per-user.md)) |
| A retry after the stored key is gone (24 hours, or 10 minutes for a request that died) | Transfers and deposits take their id from the key, so the retry finds the first attempt ([ADR 0037](docs/adr/0037-idempotency-key-bound-to-the-operation.md)) |
| A crash after the money moved | The transfer is recorded as `Pending` first; a recovery job finishes it ([ADR 0014](docs/adr/0014-synchronous-transfers-and-recovery.md)) |
| The recovery job posts the same transfer again | The Ledger's unique idempotency key returns the original result ([ADR 0012](docs/adr/0012-idempotency.md)) |
| The request and the recovery job finish the same transfer | Optimistic concurrency on `xmin`: the later write loses ([ADR 0011](docs/adr/0011-concurrency-control.md)) |
| The money moved but the broker is down | The event waits in the module's outbox, written in the same transaction, until the broker is back ([ADR 0022](docs/adr/0022-integration-events-through-a-transactional-outbox.md)) |
| An event arrives twice | Each consumer's inbox handles it once ([ADR 0023](docs/adr/0023-rabbitmq-topology-and-idempotent-consumers.md)) |
| A transfer that keeps failing, or an event the broker keeps refusing | Set aside after 5 attempts, so the others go on; an operator sends it back ([ADR 0035](docs/adr/0035-set-aside-what-keeps-failing.md)) |
| The mail server is down, or the process dies while sending | A notification is stored first and sent from its row by a job of its own: late, perhaps twice, never lost |
| The Notifications service is down | Money still moves and only `/notifications` fails, with 502. Its queue keeps the events, and once it is back each customer is told once ([ADR 0042](docs/adr/0042-notifications-as-a-service-of-its-own.md), [ExtractionFailureScenarioTests](tests/Banking.IntegrationTests/ExtractionFailureScenarioTests.cs)) |
| The bank is down while e-mails wait | The service still answers with the keys it read before. An e-mail needs an address from Identity, so it waits without counting an attempt, and goes out once the bank is back ([ADR 0040](docs/adr/0040-the-address-is-asked-for-when-sending.md)) |
| A stored balance drifts from its postings | The nightly reconciliation finds it and keeps the difference; nothing is corrected automatically ([ADR 0036](docs/adr/0036-daily-ledger-reconciliation.md)) |
| Someone makes the application run their SQL | It connects as a role that only works with rows: no `DROP`, no `ALTER`, no trigger switched off ([ADR 0033](docs/adr/0033-an-owner-role-and-an-application-role.md)) |
| Someone changes the audit trail afterwards | Triggers refuse `UPDATE`, `DELETE` and `TRUNCATE`; a keyed hash chain shows what got past them ([ADR 0026](docs/adr/0026-audit-log-fed-by-events.md), [ADR 0027](docs/adr/0027-audit-hash-chain-with-a-key-outside-the-database.md)) |

## Repository layout

```
src/
  Banking.Api/                    the monolith: host and composition root of every module but Notifications
  Gateway/
    Banking.Gateway/              the one address customers know: forwards to the two hosts
  Services/
    Notifications/                Banking.Notifications.Service: host of the Notifications module
  BuildingBlocks/
    Banking.SharedKernel/         Money, Currency, Result, Error
    Banking.Web/                  problem details, JWT validation, Idempotency-Key filter and store, health checks, logging, traces and metrics, rate limits, trusted proxies, refusal of local passwords
    Banking.Messaging/            outbox and relay, inbox and consumers, RabbitMQ topology
  Modules/
    Identity/                     Domain / Application / Infrastructure / Contracts / Presentation
    Ledger/                       Domain / Application / Infrastructure / Contracts / Presentation
    Transfers/                    Domain / Application / Infrastructure / Contracts / Presentation
    Notifications/                Domain / Application / Infrastructure / Presentation
    Audit/                        Domain / Infrastructure
tools/
  Banking.Ops/                    operator command line: migrate the databases, send dead letters back, release refused outbox messages and unsent notifications
db/
  init/                           databases, roles and privileges, run once per server and database
  move-notifications.sh           copies the notifications schema out of the bank's database, once
deploy/
  compose.yml                     the whole bank in containers, with Production settings
  otel-collector.yml              takes everybody's logs, traces and metrics and passes them on
  prometheus/                     the alarms, and their tests
  new-env.ps1, smoke.ps1          make its secrets; try it as a customer
tests/
  Banking.UnitTests/              domain rules, no database
  Banking.ArchitectureTests/      dependency rules between modules and layers
  Banking.IntegrationTests/       the real API, service and gateway on a real PostgreSQL and RabbitMQ through Testcontainers
docs/
  adr/                            architecture decision records
  alerts.md                       each alarm: what it means, what to do first
  architecture.md                 C4 diagrams, a transfer from request to e-mail, the move of Notifications
  deployment.md                   processes, order, secrets, TLS, backup
  move-notifications.md           how a running bank hands Notifications over to the service
  roadmap.md
```

## Getting started

Prerequisites: .NET SDK 10.0.203 or later (any 10.0 feature band, see `global.json`) and Docker.

```bash
dotnet tool restore                 # dotnet-ef, pinned in .config/dotnet-tools.json
docker compose up -d                # local PostgreSQL 18 on 5432, RabbitMQ 4 on 5672 (management UI on 15672), Valkey on 6379, Mailpit on 1025 (inbox on 8025), Aspire Dashboard on 18888, Prometheus on 9090
dotnet build Banking.slnx
dotnet test --solution Banking.slnx # integration tests start their own PostgreSQL, RabbitMQ, Valkey and Mailpit containers
```

The server has two databases, each with two roles ([db/init](db/init), [ADR 0033](docs/adr/0033-an-owner-role-and-an-application-role.md)):

| Database | Used by | Connects as | Migrations run as |
|---|---|---|---|
| `banking` | `Banking.Api` | `banking_app` | `banking_owner` |
| `banking_notifications` | `Banking.Notifications.Service` | `notifications_app` | `notifications_owner` |

An application role may only work with rows (on `audit.records`, only add and read): it cannot drop, alter or truncate a table, nor switch the audit triggers off, whatever SQL it is made to run. Neither service's roles can connect to the other's database. `docker compose up` creates all of this on a **fresh** volume; for an existing one follow [docs/move-notifications.md](docs/move-notifications.md), or start over with `docker compose down -v`.

Migrations are applied as an explicit step, never at startup ([ADR 0010](docs/adr/0010-persistence-with-ef-core.md)), and as the owner. `Banking.Ops` applies those of every module; the same command runs in a deployment, and makes the databases of the tests. In PowerShell:

```powershell
$env:ConnectionStrings__Banking = "Host=localhost;Port=5432;Database=banking;Username=banking_owner;Password=banking_owner"
dotnet run --project tools/Banking.Ops -- database migrate bank
$env:ConnectionStrings__Notifications = "Host=localhost;Port=5432;Database=banking_notifications;Username=notifications_owner;Password=notifications_owner"
dotnet run --project tools/Banking.Ops -- database migrate notifications
Remove-Item Env:ConnectionStrings__Banking, Env:ConnectionStrings__Notifications   # or applications started here would connect as the owner
```

Four secrets never go into the repository: a MediatR license key (free Community license, [ADR 0015](docs/adr/0015-use-mediatr.md)), the RSA key that signs access tokens, the key of the audit hash chain, and the Notifications service's client secret (see [Service identity](#service-identity)). The API refuses to start without the signing key and the audit key, the Notifications service without its client secret. Generate them in PowerShell and store them with user-secrets, each with the process that needs it: the API gets only the hash of the client secret, the service the secret itself, and the signing key never leaves the API. `SeedTeller` is optional: the API creates that teller when it starts, and without one nobody can pay cash in.

```powershell
$rsa = [System.Security.Cryptography.RSA]::Create(2048)
dotnet user-secrets set "Jwt:SigningKey" ([Convert]::ToBase64String($rsa.ExportPkcs8PrivateKey())) --project src/Banking.Api
dotnet user-secrets set "AuditChain:Key" ([Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))) --project src/Banking.Api
$secret = [System.Security.Cryptography.RandomNumberGenerator]::GetHexString(64, $true)
dotnet user-secrets set "ServiceClients:notifications:SecretHashes:0" ([Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($secret)))) --project src/Banking.Api
dotnet user-secrets set "IdentityClient:ClientSecret" $secret --project src/Services/Notifications/Banking.Notifications.Service
dotnet user-secrets set "MediatR:LicenseKey" "<your key>" --project src/Banking.Api
dotnet user-secrets set "MediatR:LicenseKey" "<your key>" --project src/Services/Notifications/Banking.Notifications.Service
dotnet user-secrets set "SeedTeller:Email" "teller@example.com" --project src/Banking.Api
dotnet user-secrets set "SeedTeller:Password" "<12+ characters: upper, lower, digit and symbol>" --project src/Banking.Api
dotnet run --project src/Banking.Api
dotnet run --project src/Services/Notifications/Banking.Notifications.Service   # in a second terminal
dotnet run --project src/Gateway/Banking.Gateway                               # in a third
```

Customers use the gateway, `http://localhost:5100`. Behind it the API listens on `http://localhost:5104` and the Notifications service on `http://localhost:5105`. They may start in any order and run without each other, with one exception: the service's queue exists only after its first start, and events published before that are kept in `banking.events.unrouted` and told to nobody. So on a new installation start the service once before customers come.

### In containers

Each process has a Dockerfile next to its project: built with the SDK, shipped with the runtime only, run as a user without rights. [deploy/compose.yml](deploy/compose.yml) starts all of them as they would run in production, beside local development and without touching it:

```powershell
pwsh deploy/new-env.ps1                                     # once: makes deploy/.env with fresh secrets
docker compose -f deploy/compose.yml up -d --build --wait
pwsh deploy/smoke.ps1                                       # registers, pays in, waits for the e-mail
```

Only the gateway can be reached, on `http://localhost:8080`. The databases are migrated by a container of their own before the applications start. Outside Development an application refuses to start with a password from this repository. CI builds the images and runs the same three commands. Everything else (order, secrets, TLS, backup, replacing a key) is in [docs/deployment.md](docs/deployment.md), and the reasons in [ADR 0044](docs/adr/0044-containers-from-our-own-dockerfiles.md).

### Health, logs, traces and metrics

All three answer the same health checks, each for itself: the gateway does not forward them, and is ready as soon as it runs, since one service being down is no reason to close the other. Liveness: `GET /health` or `/health/live` (no dependencies). Readiness: `GET /health/ready` (503 without PostgreSQL; `Degraded` but still 200 without RabbitMQ or Valkey, since most requests do not need them; [ADR 0028](docs/adr/0028-health-liveness-and-readiness.md)). The Notifications service is also not ready until it has read the API's public keys once: without them it would answer valid tokens with 401. After that it keeps them, and goes on answering while the API is down.

Logs go to the console (readable lines in Development, one JSON object per line elsewhere) and, when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, over OTLP as well. `dotnet run` sets it to the OpenTelemetry Collector of `docker compose` (`launchSettings.json`), the one address an application knows; the collector passes everything on to the Aspire Dashboard, and the metrics to Prometheus as well ([ADR 0045](docs/adr/0045-a-collector-between-the-processes-and-what-reads-them.md)). Open `http://localhost:18888` and look under Structured logs. Each request is one event with its route, status, duration, user id and trace id; e-mail addresses are masked and secrets removed before any log leaves the process. Levels are set under `Serilog:MinimumLevel` in `appsettings.json` ([ADR 0029](docs/adr/0029-logs-through-serilog-masked-and-sent-over-otlp.md)).

Traces and metrics go the same way, with the OpenTelemetry SDK, under the same service name (`banking-gateway`, `banking-api` or `banking-notifications`): look under Traces and Metrics. A trace follows an event across the outbox and the broker: the outbox row keeps the request's `traceparent`, the relay publishes as its child and puts its own span into the message's headers, and each consumer continues from there, so `POST /accounts` at the gateway and in the API, the publishing a second later and the Audit consumer's work are one trace. Health probes are not traced, nor are database commands made for no request or message (the relays' polling) ([ADR 0030](docs/adr/0030-traces-across-the-outbox-and-the-broker.md)).

Besides what ASP.NET Core, Npgsql and the runtime measure, the bank has metrics of its own, all under `Banking.*` ([ADR 0031](docs/adr/0031-what-the-bank-measures.md)):

| Metric | What it tells |
|---|---|
| `banking.transfers` (`banking.transfer.status`, `error.type`) | Transfers that reached a final status, counted once when it is stored, by the request or the recovery job |
| `banking.outbox.oldest_waiting_age` (`banking.module`) | Seconds the oldest unpublished event of a module has waited; grows while the broker is down or a relay is stuck |
| `banking.outbox.set_aside` (`banking.module`) | Outbox messages the broker refused too often, waiting for a person; anything above 0 is an alarm |
| `banking.consumer.dead_lettered` (`banking.consumer`, `error.type`) | Messages a consumer set aside in its dead letter queue |
| `banking.notifications.oldest_waiting_age` | Seconds the oldest unsent notification has waited; grows while the mail server is down, which counts no failure |
| `banking.notifications.set_aside` | Notifications that failed too often, waiting for a person; anything above 0 is an alarm |
| `banking.notifications.delivered` | Notifications the mail server took |
| `banking.notifications.failed` (`error.type`) | Attempts to send one that failed, with the server's code, such as `RecipientNotAccepted 550` |
| `banking.audit.chain_intact` | 1 if the last verification found the audit chain intact, 0 if not; no value before the first one or after one that failed |
| `banking.rate_limit.rejected` (`banking.rate_limit.policy`, `error.type`) | Requests refused by a rate limit (429), or refused because Valkey could not count them (503) |
| `banking.rate_limit.unchecked` (`banking.rate_limit.policy`) | Requests let through unchecked while Valkey was down |
| `banking.reconciliation.differences` | Differences the latest ledger reconciliation found; anything above 0 is an alarm; no value before the first run |
| `banking.reconciliation.last_run_timestamp` | When that run finished; the count alone looks the same on the day the job stops running |
| `banking.transfers.set_aside` | Transfers the recovery job gave up on, waiting for a person; anything above 0 is an alarm |
| `banking.health.healthy` (`banking.health.check`) | 1 if the instance reached PostgreSQL, RabbitMQ, Valkey or the API's keys at its last look, 0 if not |

Tags never carry an account, a user or a message id.

### Alarms

Prometheus evaluates 19 alarms over these metrics and the broker's own queue numbers: `http://localhost:9090/alerts`. [docs/alerts.md](docs/alerts.md) says for each what it means and what to do first. The rules are tested twice: `promtool` checks when each goes off and when not ([rules.test.yml](deploy/prometheus/rules.test.yml)), and `AlertRulesTests` that every metric they name is one the applications have, since a renamed metric would silence its alarm for good. Nobody is told yet; that takes Alertmanager and somebody on call ([ADR 0046](docs/adr/0046-alarms-in-prometheus-tested-like-code.md)).

### E-mail

The Notifications consumer only stores a notification, in the same transaction as its inbox row: an e-mail cannot be rolled back, so none is sent before the commit. A job looks every 2 seconds for what waits (`NotificationDelivery` settings), takes one row at a time with `FOR UPDATE SKIP LOCKED`, sends it and marks it, so several instances share the work. If the process dies between sending and marking, that one e-mail goes out again, with the same `Message-ID` ([ADR 0039](docs/adr/0039-e-mails-sent-after-the-commit.md)).

In development every e-mail ends in Mailpit, which delivers none: read them at `http://localhost:8025`. Elsewhere set `Smtp:Host`, `Smtp:Port`, `Smtp:From` and, if the server asks for them, `Smtp:UserName` and `Smtp:Password`; the Notifications service does not start without a host. The connection is encrypted (`Smtp:Security`: `StartTls` by default, or `TlsOnConnect`), and nothing is sent if the server offers no encryption. `None` is for Mailpit, and is refused together with a user name.

The address is asked from Identity right before each e-mail goes out (`GET /internal/users/{id}/contact`), with the Notifications service's own token, and kept nowhere else: events carry no address, because the audit log keeps every event for good. A changed address is used from the next e-mail on. While Identity cannot be reached, refuses the service or answers with an error, nothing is counted and every e-mail waits, as during a mail server outage; a user Identity does not know (404) counts an attempt and is set aside after the last one ([ADR 0040](docs/adr/0040-the-address-is-asked-for-when-sending.md)).

### Gateway

`Banking.Gateway` is an ASP.NET Core application around [YARP](https://learn.microsoft.com/aspnet/core/fundamentals/servers/yarp/yarp-overview). It forwards requests and decides nothing about the bank: it has no database and no keys, and each service still checks every token itself.

- **What is public is a list in code** (`GatewayRoutes`): `/auth`, `/me`, `/accounts`, `/transfers`, `/notifications`. Everything else is a 404 there: `/internal`, the key set, the health checks, and whatever a service adds next. A test compares the list with the endpoints both services have, so a new one needs a decision.
- **Traces start at the gateway.** A `traceparent`, `tracestate` or `baggage` from outside is dropped before anything reads it: a caller neither chooses the trace id in the bank's logs nor switches recording off.
- **The customer's address reaches the services** in `X-Forwarded-For`, with the scheme and the host in `-Proto` and `-Host`; what the caller sent under these names is replaced. The services believe them only from `TrustedProxies:Addresses` and `TrustedProxies:Networks` (CIDR), and without any they ignore them: every customer then counts as one address in the rate limits. The gateway has the same setting, for a load balancer in front of it.
- **It asks once.** A service that cannot be reached gives a 502, one that stays silent for 30 seconds (`Upstreams:Timeout`) a 504. The gateway does not know whether the money moved, so it never sends a request again; the customer can, with the same Idempotency-Key.

`Upstreams:Bank` and `Upstreams:Notifications` say where the services are; plain http needs `Upstreams:AllowHttp`. Only the gateway should be reachable from the internet ([ADR 0043](docs/adr/0043-one-gateway-in-front.md)).

### Signing keys

Access tokens are signed with `Jwt:SigningKey`. Each token names its key in the `kid` header: the key's RFC 7638 thumbprint, a hash of its public half, so no id is configured by hand. The public halves are published at `GET /.well-known/jwks.json`, and a service that only checks tokens, such as Notifications, is given `Jwt:JwksUrl` instead of a key: it can check a token, never make one. Over plain http only with `Jwt:AllowHttpJwks`, between services on a private network.

A key is replaced in three steps, and nobody is signed out:

1. **Publish the next key.** Every instance gets its public half in `Jwt:AdditionalPublicKeys:0`. It is accepted and published, and signs nothing yet. Wait until every instance runs with it, and an hour for services that cache the key set.
2. **Sign with it.** `Jwt:SigningKey` becomes the next key; the previous key's public half moves to `Jwt:AdditionalPublicKeys:0`, so its tokens stay valid.
3. **Remove the previous key** once its last token has expired (15 minutes after the last instance took step 2).

```powershell
$next = [System.Security.Cryptography.RSA]::Create(2048)
[Convert]::ToBase64String($next.ExportSubjectPublicKeyInfo())   # its public half, for step 1
[Convert]::ToBase64String($next.ExportPkcs8PrivateKey())        # the private key, for step 2 only
```

The application does not start with a key that cannot be read, one shorter than 2048 bits, a key listed twice, or both a signing key and a JWKS URL ([ADR 0038](docs/adr/0038-signing-keys-published-with-key-ids.md)).

### Service identity

A service asks Identity in its own name, not a user's: OAuth 2.0 client credentials (RFC 6749 §4.4). It sends its client id and secret to `POST /internal/oauth/token` in a Basic header, each form-url-encoded first, with `grant_type=client_credentials`, and gets a token for 5 minutes (`Jwt:ServiceTokenLifetime`). Notifications keeps it until a minute before it expires, and fetches a new one once if Identity refuses it earlier.

Identity knows its clients from configuration: `ServiceClients:{client id}:Scopes` and `ServiceClients:{client id}:SecretHashes`, the SHA-256 of each secret in hex; the secret itself is held by the client alone (`IdentityClient:ClientSecret`). To replace a secret, add the next one's hash as `SecretHashes:1`, give the client the next secret, then remove the previous hash.

A service token is made for `Jwt:ServiceAudience` (`banking-internal`), a user's for `Jwt:Audience` (`banking-api`), and each is checked by a scheme of its own: a service token is refused on every customer endpoint, and a user's token, even the user's own, on every `/internal` endpoint. An endpoint opens itself to services with `[ServiceScope("...")]`; a service token without that scope gets 403. The two audiences must differ, or the API does not start ([ADR 0041](docs/adr/0041-services-sign-in-as-themselves.md)).

`/internal` is for the bank's own services, which call it directly; the gateway does not forward it. The address lookup is not rate limited, since Notifications asks once for every e-mail; the token endpoint is, like everything else.

### Retention

Rows that have outlived their use are removed every hour, 1000 at a time, by each module's own jobs (`Cleanup` settings, [ADR 0034](docs/adr/0034-retention-each-module-removes-its-own-rows.md)):

| Table | Removed | After |
|---|---|---|
| `*.outbox` | published rows (a waiting row is never removed) | 7 days |
| `*.inbox` | handled messages; must outlive a dead letter (below) | 30 days |
| `idempotency.requests` | completed keys | 24 hours |
| `idempotency.requests` | keys whose request never finished (its process died) | 10 minutes |
| `identity.sessions` | sessions ended by expiry or revocation, with their refresh tokens | 30 days |
| dead letter queues | messages nobody sent back (`MessageConsumers:DeadLetterRetention`, the queue's message TTL) | 14 days |

`audit.records`, notifications and reconciliation runs are never removed. A key given back after 10 minutes lets a retry run its request again. A transfer or a deposit works out its id from the key, so the retry finds what the first request did and moves no money a second time; opening an account would open a second one. Each key given back is logged as a warning.

### When a message cannot get through

- **The outbox:** a message the broker refuses (a nack, or returned) counts an attempt and waits before the next one, 5 seconds doubled each time (`OutboxRelay:RetryDelay`), while the messages behind it go on; after 5 attempts (`OutboxRelay:MaxAttempts`, about 75 seconds) it is set aside. A broker that cannot be reached counts nothing. `banking.outbox.set_aside` shows how many wait for a person, and an error is logged.
- **The recovery job:** each stuck transfer is finished in a transaction of its own; one that fails 5 times (`TransferRecovery:MaxAttempts`) is set aside (`transfers.transfers.recovery_set_aside_at`) and logged as an error.
- **An e-mail:** one the mail server refuses, or that breaks the connection, waits 1 minute, doubled each time (`NotificationDelivery:RetryDelay`), and is set aside after 5 attempts (`NotificationDelivery:MaxAttempts`, about 15 minutes). A mail server that cannot be reached, or that refuses the bank itself, counts nothing. The row and the log keep the server's code only, never its text, which may repeat the address.
- **A consumer:** a message it gives up on waits in its dead letter queue (see Retention).

Once the cause is fixed, an operator sends them back with `tools/Banking.Ops`, which reads its settings from the environment under the names the applications use (`ConnectionStrings__RabbitMq`, `RabbitMq__Exchange`, `ConnectionStrings__Banking` for the outbox, `ConnectionStrings__Notifications` for notifications):

```bash
dotnet run --project tools/Banking.Ops -- dead-letters replay notifications                # every dead letter of a consumer
dotnet run --project tools/Banking.Ops -- dead-letters replay notifications --message <id> # or one
dotnet run --project tools/Banking.Ops -- outbox release ledger [--message <id>]          # refused outbox messages, set aside or waiting
dotnet run --project tools/Banking.Ops -- notifications release [--notification <id>]     # unsent notifications, set aside or waiting
```

A dead letter goes back to its own consumer's queue only, not to every consumer of the event ([ADR 0035](docs/adr/0035-set-aside-what-keeps-failing.md)). A transfer set aside by the recovery job is given back with SQL for now: `UPDATE transfers.transfers SET recovery_attempts = 0, recovery_error = NULL, recovery_set_aside_at = NULL WHERE id = '...'`.

### Reconciliation

Every night from 02:00 Turkish time (`Reconciliation:RunAt`, `Reconciliation:TimeZone`) the Ledger checks that it agrees with itself:

1. Every journal entry is balanced: its debits equal its credits, per currency.
2. Every account's stored balance is the sum of its postings, which are the source of truth.
3. The books balance, per currency: the accounts that grow with debits (assets, expenses) hold as much as those that grow with credits (liabilities, income).

It reads one snapshot of the ledger (a `REPEATABLE READ` transaction), accounts 1000 at a time, without blocking anyone who writes. What it read and every difference it found go to `ledger.reconciliation_runs` and `ledger.reconciliation_differences`, which the application may add to and read, never change. A difference is logged as critical and shows in `banking.reconciliation.differences`; nothing is corrected, a person looks at it. Every instance looks each minute whether the day is due; a PostgreSQL advisory lock and the unique day let one of them run it, once. An application that is down at 02:00 runs it when it is back, the same day ([ADR 0036](docs/adr/0036-daily-ledger-reconciliation.md)).

### Rate limits

Counted in Valkey (Redis protocol, BSD-licensed server), so every instance of the API and of the Notifications service counts against the same limit. Each check is one Lua script, run by Valkey as a single step and on Valkey's clock. A refused request gets `429` with `Retry-After` and `errorCode: "rate_limited"` ([ADR 0032](docs/adr/0032-rate-limits-counted-in-valkey.md)).

| Policy | Where | Limit | Counted per | Algorithm | Without Valkey |
|---|---|---|---|---|---|
| `login` | `POST /auth/login` | 10 / minute | address | sliding window | refused (`503`) |
| `login-target` | `POST /auth/login` | 4 / 15 minutes | e-mail and address together | sliding window | refused (`503`) |
| `register` | `POST /auth/register` | 5 / hour | address | sliding window | let through |
| `refresh` | `POST /auth/refresh` | 30 / minute | address | sliding window | let through |
| `money` | `POST /transfers`, `POST /accounts/{id}/deposits` | 30 / minute | customer | token bucket | let through |
| `general` | everything but `/health` | 300 / minute | customer, or address | token bucket | let through |

`login-target` stops one attempt short of Identity's lockout (5), and counts an address together with the e-mail: one address cannot lock a customer out, and a customer signing in from elsewhere does not wait for whoever is guessing. A successful sign-in clears it. Keys hold a hash of the address or e-mail, never the value, and expire with their window. Limits can be changed under `RateLimits:Policies:{name}` (`PermitLimit`, `Window`). The address is the connection's: behind a proxy, set up forwarded headers for that proxy alone, or every caller shares the proxy's address.

The OpenAPI document is served at `/openapi/v1.json` in Development. `src/Banking.Api/Banking.Api.http` contains ready-to-send requests: register, sign in, then paste the access token into `@token`.

## API

Every endpoint needs `Authorization: Bearer <access token>` except register, login, refresh and the key set. The `/internal` endpoints are for the bank's services, with a service token ([Service identity](#service-identity)).

| Endpoint | Does | Idempotency-Key |
|---|---|---|
| `POST /auth/register` | Creates a customer (e-mail and password) | |
| `POST /auth/login` | Returns an access token (15 minutes) and a refresh token (14 days) | |
| `POST /auth/refresh` | Exchanges a refresh token for a new pair; a reused one ends the session | |
| `POST /auth/logout` | Ends the session of a refresh token | |
| `GET /me` | Who the token belongs to | |
| `GET /.well-known/jwks.json` | The public keys access tokens are signed with (JWKS), for services that check tokens. Not forwarded by the gateway | |
| `POST /accounts` | Opens an account in a currency (customers) | required |
| `GET /accounts` | Lists the caller's own accounts | |
| `GET /accounts/{id}` | Returns the account and its balance (its owner) | |
| `GET /accounts/{id}/entries` | What happened on the account, newest first, in pages: `limit`, `after` (its owner) | |
| `POST /accounts/{id}/deposits` | Pays cash in (tellers only) | required |
| `POST /transfers` | Moves money from the caller's own account; 201 `Completed` or 422 with `transferId` | required |
| `GET /transfers/{id}` | Returns a transfer's status and failure reason (who requested it) | |
| `GET /notifications` | The caller's notifications, newest first, in pages: `limit`, `after` (the Notifications service) | |
| `POST /internal/oauth/token` | A service's token, for its client id and secret (client credentials) | |
| `GET /internal/users/{id}/contact` | A user's e-mail address (services with `identity.contact.read`). Not forwarded by the gateway, like everything under `/internal` | |

Errors are RFC 9457 problem details with a stable `errorCode` ([ADR 0013](docs/adr/0013-http-api-layer.md)).

## Architecture decisions

| # | Decision |
|---|---|
| [0001](docs/adr/0001-record-architecture-decisions.md) | Record architecture decisions |
| [0002](docs/adr/0002-use-postgresql.md) | Use PostgreSQL as the primary database |
| [0003](docs/adr/0003-modular-monolith-with-ledger-as-posting-engine.md) | Modular monolith with the Ledger as a posting engine |
| [0004](docs/adr/0004-build-and-test-tooling.md) | Build and test tooling |
| [0005](docs/adr/0005-use-controllers-for-http-endpoints.md) | Use controllers for HTTP endpoints |
| [0006](docs/adr/0006-money-representation-and-rounding.md) | Money: representation, rounding and where it lives |
| [0007](docs/adr/0007-results-for-business-outcomes.md) | Results for business outcomes, exceptions for bugs |
| [0008](docs/adr/0008-identifiers.md) | Identifiers: UUIDv7 and strongly typed ids |
| [0009](docs/adr/0009-double-entry-ledger-model.md) | Double-entry ledger model |
| [0010](docs/adr/0010-persistence-with-ef-core.md) | Persistence with EF Core: direct mapping, one context per module, explicit migrations |
| [0011](docs/adr/0011-concurrency-control.md) | Concurrency control: row locks for balances, optimistic concurrency for transfers |
| [0012](docs/adr/0012-idempotency.md) | Idempotency: Idempotency-Key for HTTP, a unique key in the Ledger |
| [0013](docs/adr/0013-http-api-layer.md) | HTTP API: a Presentation project per module, problem details for errors |
| [0014](docs/adr/0014-synchronous-transfers-and-recovery.md) | Synchronous transfers with a recovery job |
| [0015](docs/adr/0015-use-mediatr.md) | Use MediatR for commands and queries |
| [0016](docs/adr/0016-integration-test-database-per-class.md) | Integration tests: a database per test class, copied from a template |
| [0017](docs/adr/0017-identity-with-aspnet-core-identity-and-own-jwts.md) | Identity: ASP.NET Core Identity's core, with our own tokens |
| [0018](docs/adr/0018-access-and-refresh-tokens.md) | Tokens: short RS256 access tokens, rotating refresh tokens in sessions |
| [0019](docs/adr/0019-authorization-roles-and-account-ownership.md) | Authorization: roles for what you may do, ownership for what is yours |
| [0020](docs/adr/0020-idempotency-keys-per-user.md) | Idempotency keys belong to the user who sent them |
| [0021](docs/adr/0021-account-history-with-keyset-pages.md) | Account history: keyset pages ordered by posting id |
| [0022](docs/adr/0022-integration-events-through-a-transactional-outbox.md) | Publish integration events through a transactional outbox, with our own relay |
| [0023](docs/adr/0023-rabbitmq-topology-and-idempotent-consumers.md) | RabbitMQ topology and idempotent consumers |
| [0024](docs/adr/0024-what-modules-announce.md) | Events: the Ledger announces every change to a customer account |
| [0025](docs/adr/0025-notifications-module-fed-by-events.md) | Notifications: a module that learns everything from events |
| [0026](docs/adr/0026-audit-log-fed-by-events.md) | Audit log: an append-only module fed by every event |
| [0027](docs/adr/0027-audit-hash-chain-with-a-key-outside-the-database.md) | Audit hash chain: a keyed hash per record, with the key outside the database |
| [0028](docs/adr/0028-health-liveness-and-readiness.md) | Health: liveness checks nothing, readiness checks only what a request needs |
| [0029](docs/adr/0029-logs-through-serilog-masked-and-sent-over-otlp.md) | Logs: Serilog under ILogger, masked before they leave, sent over OTLP |
| [0030](docs/adr/0030-traces-across-the-outbox-and-the-broker.md) | Traces: OpenTelemetry, carried across the outbox and the broker |
| [0031](docs/adr/0031-what-the-bank-measures.md) | Metrics: what the bank measures, and when a value means "nobody knows" |
| [0032](docs/adr/0032-rate-limits-counted-in-valkey.md) | Rate limits, counted in Valkey |
| [0033](docs/adr/0033-an-owner-role-and-an-application-role.md) | Database roles: an owner for migrations, an application role that only works with rows |
| [0034](docs/adr/0034-retention-each-module-removes-its-own-rows.md) | Retention: each module removes its own rows, in batches |
| [0035](docs/adr/0035-set-aside-what-keeps-failing.md) | Set aside what keeps failing, and send it back with an operator tool |
| [0036](docs/adr/0036-daily-ledger-reconciliation.md) | Daily ledger reconciliation: one snapshot, once a day, nothing corrected |
| [0037](docs/adr/0037-idempotency-key-bound-to-the-operation.md) | The Idempotency-Key is bound to the operation: transfers and deposits take their id from it |
| [0038](docs/adr/0038-signing-keys-published-with-key-ids.md) | Publish the signing keys as a JWKS, and name the key in every token |
| [0039](docs/adr/0039-e-mails-sent-after-the-commit.md) | Send e-mails after the commit, from a delivery worker |
| [0040](docs/adr/0040-the-address-is-asked-for-when-sending.md) | Ask Identity for the e-mail address when sending, never carry it in an event |
| [0041](docs/adr/0041-services-sign-in-as-themselves.md) | Services sign in as themselves: client credentials, an audience of their own |
| [0042](docs/adr/0042-notifications-as-a-service-of-its-own.md) | Take Notifications out of the monolith, with a database of its own |
| [0043](docs/adr/0043-one-gateway-in-front.md) | Put one gateway in front: an allow list of paths, our own traces, the caller's address passed on |
| [0044](docs/adr/0044-containers-from-our-own-dockerfiles.md) | Run the bank in containers built from our own Dockerfiles, with secrets only from outside |
| [0045](docs/adr/0045-a-collector-between-the-processes-and-what-reads-them.md) | Put an OpenTelemetry Collector between the processes and what reads their telemetry |
| [0046](docs/adr/0046-alarms-in-prometheus-tested-like-code.md) | Raise alarms in Prometheus, from rules tested like code |
| [0047](docs/adr/0047-diagrams-in-mermaid-next-to-the-text.md) | Draw the architecture in Mermaid, next to the text: C4 levels as flowcharts |
