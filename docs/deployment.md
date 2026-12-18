# Deploying the bank

How the bank runs outside a developer's machine: what there is to run, in which order, which secrets it needs, and what an operator does with it afterwards. [deploy/compose.yml](../deploy/compose.yml) is that description in a form Docker can start, on one machine. What it cannot show (TLS, more than one instance, a real mail server) is under [Before real customers](#before-real-customers).

## Try it

```bash
pwsh deploy/new-env.ps1                                  # once: makes deploy/.env with fresh secrets
docker compose -f deploy/compose.yml up -d --build --wait
pwsh deploy/smoke.ps1                                    # registers, pays in, waits for the e-mail
```

The gateway answers on `http://localhost:8080`, Mailpit shows the e-mails on `http://localhost:8026`, the Aspire Dashboard logs, traces and metrics on `http://localhost:18889`, and Prometheus the alarms on `http://localhost:9091/alerts`. The project (`banking-deploy`) has containers, volumes and ports of its own, so local development can run beside it. `docker compose -f deploy/compose.yml down` stops it; `down -v` also deletes its data.

`smoke.ps1` registers a customer each time, and an address may register five an hour: the sixth run within an hour is answered with 429.

## What runs

| Process | Image | Port | Reached by | Needs to be ready | Instances |
|---|---|---|---|---|---|
| Gateway | `banking-gateway` | 8080 | customers, through something that ends TLS | nothing | any number |
| API (the monolith) | `banking-api` | 8080, inside | gateway, Notifications | PostgreSQL | any number |
| Notifications | `banking-notifications` | 8080, inside | gateway | its database, and the API once, for its public keys | any number |
| Migrations, operator commands | `banking-ops` | none | nobody | PostgreSQL | one run at a time, then it ends |
| PostgreSQL 18, RabbitMQ 4, Valkey 9 | their own | inside | the API and Notifications | | |
| OpenTelemetry Collector | its own | 4317, inside | every process, to hand over its logs, traces and metrics | nothing | one |
| Prometheus | its own | 9090 | operators | nothing | one |

**Only the gateway has a door to the outside**, and it is not in the network of the databases, so whoever breaks into it finds no database to talk to. Each service still checks every token itself.

Every application container runs as a user without rights, with a read-only file system (`/tmp` aside) and no Linux capabilities.

### Health

| Question | Endpoint | On a "no" |
|---|---|---|
| Is the process alive? | `/health/live` | restart it |
| May it get requests? | `/health/ready` | send it none, and do not restart it |

Give an orchestrator both. Compose knows one kind of check and uses the first. An application started while the database is down stays up and not ready, and works once the database is back, the configured teller included. RabbitMQ or Valkey being down does not make an instance unready ([ADR 0028](adr/0028-health-liveness-and-readiness.md)).

## Order

1. **PostgreSQL, RabbitMQ, Valkey.** On a new server run `db/init` once as a superuser: roles, privileges, the second database, then the roles' passwords. The PostgreSQL image does this by itself on an empty volume.
2. **Migrations**, as the owner of each database, to the end:

   ```bash
   banking-ops database migrate bank            # ConnectionStrings__Banking, as banking_owner
   banking-ops database migrate notifications   # ConnectionStrings__Notifications, as notifications_owner
   ```

   A failed migration must stop the deployment: the applications do not check the schema. They cannot migrate either, since their roles may not change a table ([ADR 0033](adr/0033-an-owner-role-and-an-application-role.md)). Running it again is safe.
3. **The API.**
4. **Notifications.** It must have started once before customers come: its queue exists from then on, and events published before that are told to nobody.
5. **The gateway**, last: from here on there are customers.

A bank that still has Notifications inside the API goes through [move-notifications.md](move-notifications.md) first.

### A new version without closing the bank

Compose replaces the only container of each service, so requests fail for some seconds. With two or more instances behind a load balancer or an orchestrator, none need to:

1. Migrate. **The old version is still running**, so a migration may only add: a new table, a column that may be null or has a default. What the old version uses is removed one release later, when nobody reads it any more.
2. Replace the instances one at a time: start the new one, wait for `/health/ready`, then send SIGTERM to an old one. It finishes its requests and messages, for at most 30 seconds; allow it 35 before killing it.
3. The same for Notifications, then the gateway. Events wait in their queue meanwhile. Between two releases an event may only gain fields: old and new instances read the same queue.

Going back is the same with the previous images, and works because the migration only added. Migrations themselves are not undone.

## Settings and secrets

The applications read everything from environment variables (`Section__Key`). [deploy/compose.yml](../deploy/compose.yml) shows all that are needed, [deploy/.env.example](../deploy/.env.example) the secrets among them.

| Secret | Held by | If it leaks |
|---|---|---|
| `Jwt:SigningKey` | the API | Whoever has it signs in as anybody. Replace it at once |
| `AuditChain:Key` | the API | The audit log can be altered without a trace |
| `ServiceClients:notifications:SecretHashes` | the API | Only a hash of a long random value: useless |
| `IdentityClient:ClientSecret` | Notifications | Reads e-mail addresses, from inside the network |
| `banking_owner`, `notifications_owner` passwords | the migration step only | Changes tables, switches the audit triggers off |
| `banking_app`, `notifications_app` passwords | their application | Reads and writes rows |
| RabbitMQ password | the API, Notifications | Reads events, forges them |
| `SeedTeller:Password` | the API, until the first start | Pays in money that does not exist |

- **In git there is only `.env.example`, with empty values.** `deploy/.env` is ignored by git and kept out of the images. It is for one machine: in production the same names come from a secret store (Azure Key Vault, AWS Secrets Manager, Vault, Kubernetes secrets). Environment variables can be read by whoever may inspect the container, `docker inspect` included.
- **The passwords of local development are refused.** Outside `Development` the API and Notifications do not start if the password in a connection string is the user's own name, which is how all of them look in this repository. An image runs as `Production` unless it is told otherwise.
- **Plain http is refused as well**, unless allowed by name: `Upstreams:AllowHttp`, `Jwt:AllowHttpJwks`, `IdentityClient:AllowHttp`. Compose allows it, because there the traffic stays on one machine. Between machines use TLS, or a network that encrypts.

### Replacing a secret

| Secret | Steps |
|---|---|
| A database role's password | Change `.env`; `up -d --wait postgres`; run `04-role-passwords.sh` (below); `up -d --wait`. **In this order:** with a password the database does not know yet, the API does not start. In between, new connections fail |
| RabbitMQ | `rabbitmqctl change_password banking <new>`, change `.env`, `up -d --wait`. Open connections stay, and events wait in the outbox |
| The Notifications service's secret | Two hashes may be valid at once ([README](../README.md#service-identity)): add the next, switch the service, remove the old one. Changing both in `.env` works too: e-mails wait for some seconds |
| The signing key | Three steps, nobody is signed out ([README](../README.md#signing-keys)). If it leaked, skip them: replace it, **then restart Notifications**, which would otherwise accept the old key for up to an hour. Every access token ends with it; customers get a new one with their refresh token |
| The audit chain key | **Cannot be replaced**: every earlier record would read as altered ([ADR 0027](adr/0027-audit-hash-chain-with-a-key-outside-the-database.md)) |
| The teller's password | `SeedTeller` only creates. An existing teller keeps the password they have |

```bash
docker compose -f deploy/compose.yml exec postgres sh /docker-entrypoint-initdb.d/04-role-passwords.sh
```

The passwords in `.env` for PostgreSQL's superuser and RabbitMQ are read by their images on an empty volume only. Changing the file alone changes nothing in a server that already has data.

## TLS and addresses

The gateway speaks plain http on 8080. In front of it belongs a load balancer or a proxy that holds the certificate. Then set, on the gateway:

| Setting | Value | Otherwise |
|---|---|---|
| `TrustedProxies:Addresses` or `:Networks` | the load balancer's address, or its network (CIDR) | All customers count as one address: ten sign-ins a minute for all of them together |
| `HTTPS_PORT` | `443` | No redirect from http to https, and a warning in the log |
| `AllowedHosts` | the bank's host name, and `localhost` for the health check | Any `Host` header is accepted |

Outside `Development` the gateway then sends http callers to https, except for health checks, and tells browsers to stay there (HSTS, 30 days).

**Name the load balancer alone in `TrustedProxies`.** Whoever is trusted there chooses the address the bank sees, and with it walks past the sign-in limit. The API and Notifications trust the gateway's address in the same way. In compose it is fixed for that reason: `GATEWAY_ADDRESS`, inside `FRONT_SUBNET`.

## Backup

**PostgreSQL is the bank.** Everything else can be rebuilt or waits for it.

| What | Back up? | Why |
|---|---|---|
| Database `banking` | yes | Ledger, users, audit log |
| Database `banking_notifications` | yes | Which notification was stored and sent |
| `AuditChain:Key` | yes, **apart from the database** | Without it the audit log can no longer be checked; kept next to it, it proves nothing |
| The other secrets | in the secret store | They can be replaced |
| RabbitMQ | no | See below |
| Valkey | no | Counters that live for an hour at most |

```bash
docker compose -f deploy/compose.yml exec -T postgres pg_dump -U banking -d banking -Fc -f /tmp/banking.dump
docker compose -f deploy/compose.yml cp postgres:/tmp/banking.dump ~/banking.dump
```

The file holds every customer's data: not into the repository, and encrypted wherever it goes.

To restore: a server on which `db/init` has run (a dump holds no roles), an empty database, `pg_restore --exit-on-error`, then the applications. **A backup nobody has restored is a hope:** restore one regularly, elsewhere, and compare the number of rows in `ledger.postings` and `audit.records`.

A nightly dump alone loses up to a day of transfers. A bank with real customers needs continuous archiving (point-in-time recovery) or a managed PostgreSQL that has it, and a replica on another machine.

**If RabbitMQ loses its data:** events not yet published wait in the outbox and go out when it is back. Events published but not yet handled are gone from the queues. The outbox still has them for 7 days, but there is no command to publish one again yet.

## Alarms

Prometheus evaluates the alarms; what each means and what to do first is in [alerts.md](alerts.md). **It tells nobody yet**: that needs Alertmanager and somebody on call. RabbitMQ measures its own queues, and Prometheus asks it directly.

An application sends its telemetry to the collector and goes on without it: with the collector down nothing in the bank waits, and after about 7 minutes `ProcessNotReporting` says that nobody is watching.

## Operator commands

```bash
docker compose -f deploy/compose.yml run --rm ops dead-letters replay notifications
```

The `ops` service holds the connection strings. The other commands are in the [README](../README.md#when-a-message-cannot-get-through).

## Before real customers

Compose on one machine shows how the parts fit. It is not a production setup:

- **One of everything.** The machine fails, and the bank is closed.
- **Valkey:** while it is down nobody can sign in, on purpose ([ADR 0032](adr/0032-rate-limits-counted-in-valkey.md)). Use a managed service, or Sentinel: `ConnectionStrings:Valkey` then names the sentinels, `sentinel1:26379,sentinel2:26379,sentinel3:26379,serviceName=banking`. That form is the client library's (StackExchange.Redis) and has not been tried with this bank.
- **RabbitMQ:** three nodes and quorum queues, or a managed service.
- **Mailpit delivers nothing.** Set `Smtp:Host`, `Smtp:Port`, `Smtp:From`, `Smtp:UserName` and `Smtp:Password`, and leave `Smtp:Security` alone: the default encrypts.
- **The Aspire Dashboard is a development tool**: no sign-in, nothing kept. Give the collector another exporter ([otel-collector.yml](../deploy/otel-collector.yml)); the applications do not change.
- **Base images move.** The Dockerfiles name `10.0-alpine`, which gets security fixes when the images are built again. Build and deploy regularly, even if no code changed, and pin digests if you need to know exactly what ran.
- **Set `MediatR:LicenseKey`** ([ADR 0015](adr/0015-use-mediatr.md)).
