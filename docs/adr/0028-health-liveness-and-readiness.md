# 0028. Health: liveness checks nothing, readiness checks only what a request needs

- **Status:** Accepted
- **Date:** 2026-12-01

## Context

`/health` answered 200 as long as the process ran. An orchestrator (Kubernetes, a load balancer) asks two different questions, and one endpoint cannot answer both:

- **Is the process stuck?** If so, restart it.
- **Can it take a request now?** If not, send traffic elsewhere until it can.

Restarting does not bring a database back. A liveness check that looked at PostgreSQL would restart every instance at once during a database outage, adding startup load and nothing else. [ADR 0022](0022-integration-events-through-a-transactional-outbox.md) left `/health` blind to the broker.

## Decision

- **`/health/live`** (and `/health`, its old address) checks nothing but that the process answers.
- **`/health/ready`** checks the dependencies:

  | Dependency | When it is down | Why |
  |---|---|---|
  | PostgreSQL | Unhealthy, 503 | No request can be served without it |
  | RabbitMQ | Degraded, still 200 | Requests do not need it; events wait in the outbox ([ADR 0022](0022-integration-events-through-a-transactional-outbox.md)). Measured: with the broker down, `POST /transfers` still answers 201 |
  | Valkey | Degraded, still 200 | Only sign-in stops without it ([ADR 0032](0032-rate-limits-counted-in-valkey.md)) |

  The rule: **a dependency makes readiness fail only if no request can be served without it.** Taking every instance out of traffic because the broker is down would stop banking that never needed the broker.
- **The checks reuse the application's own connections.** The RabbitMQ check asks the relays' publishing connection; the PostgreSQL check takes a pooled connection and runs `SELECT 1`. Ready-made packages open a new connection on every probe, every few seconds, which RabbitMQ handles badly; they also test a connection the application never uses.
- **The answer is only the status word** (`Healthy`, `Degraded`, `Unhealthy`). The endpoints are anonymous, and a detailed JSON body could reveal host names, ports and exception messages. The details go to the log.
- Each check has its own timeout (3 seconds).

Three small follow-ups carried from earlier ADRs were closed in the same step:

- Recovery settings are validated at startup ([ADR 0014](0014-synchronous-transfers-and-recovery.md)): a `StuckAfter` of zero used to race with running requests silently.
- A session ends 30 days after sign-in however often it is refreshed, and a refresh token never outlives its session ([ADR 0018](0018-access-and-refresh-tokens.md)). The error is still `auth.invalid_refresh_token`, the same answer as for every other unusable token.
- 401 and 403 written by the framework carry an `errorCode` ([ADR 0019](0019-authorization-roles-and-account-ownership.md)): `auth.unauthenticated`, `auth.forbidden`, or `auth.token_expired`. Only expiry is told apart, because it is the one case the client can fix by itself: refresh and send again. Telling a forger "your signature is wrong" would tell them something.

## Alternatives considered

- **One `/health` that checks everything:** an outage of any dependency restarts every instance.
- **The broker as a hard dependency of readiness** (as first planned): stops every request during a broker outage, although no request needs the broker.
- **Xabaril's `AspNetCore.HealthChecks.*` packages:** a new connection per probe, and one more dependency for a ten-line check.
- **A detailed JSON answer:** convenient for people, but public.

## Consequences

- An orchestrator can tell "restart me" from "do not send me traffic", and a broker or Valkey outage is visible (`Degraded`) without taking the bank down.
- Monitoring must alert on `Degraded`; the load balancer will not.
- **Known limitations:**
  - **With a teller configured, the application does not start while the database is down:** the seeder asks the database at startup and its failure stops the host. In Kubernetes that is a crash loop. *Closed in phase 6:* it starts and tries again every 5 seconds; a teller password that breaks the rules still stops it ([ADR 0044](0044-containers-from-our-own-dockerfiles.md)).
  - A load balancer whose timeout is shorter than the checks' own wins.
  - Sessions still end only through their own refresh token: no "sign out everywhere", nothing ends them when the password changes.
  - A 500 still has no `errorCode`.
