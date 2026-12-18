# 0043. Put one gateway in front: an allow list of paths, our own traces, the caller's address passed on

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

After [ADR 0042](0042-notifications-as-a-service-of-its-own.md) a client had to know two addresses, which also showed it how the bank is built inside. The `/internal` endpoints ([ADR 0040](0040-the-address-is-asked-for-when-sending.md), [ADR 0041](0041-services-sign-in-as-themselves.md)) were reachable from the internet. Two limitations of phase 5 waited for a component at the edge:

- A `traceparent` from the internet was trusted, so a caller could choose its trace id or switch recording off ([ADR 0030](0030-traces-across-the-outbox-and-the-broker.md)).
- Behind a proxy every caller shares the proxy's address; the limits per address become limits for everyone ([ADR 0032](0032-rate-limits-counted-in-valkey.md)).

## Decision

**A gateway built with YARP**, `src/Gateway/Banking.Gateway`. It has no authentication, no database, no controllers and no rate limits of its own.

**An allow list of five paths, in code** (`GatewayRoutes`): `/auth`, `/me`, `/accounts` and `/transfers` go to the bank, `/notifications` to the service. Everything else is 404.

- The plan said "everything except `/internal` goes to the monolith". A deny list leaves open whatever it forgets; an allow list keeps it closed. No spelling trick (`//internal`, `/auth/../internal`, an encoded dot or slash) is left to get around a rule. A test sends ten of them over raw TCP, each with the real service secret.
- The list is in code, not in `appsettings`, where YARP routes usually live: opening a new door to the internet goes through code review. Only the addresses are settings (`Upstreams:Bank`, `Upstreams:Notifications`).
- A test lists every endpoint of both services and fails until each is either on the list or inside on purpose.

**Tokens are still validated by the services.** A service that trusted the gateway would trust anything that reached it another way.

**The gateway does not retry.** Without an answer it cannot know whether the money moved. The client can retry safely with the same `Idempotency-Key` ([ADR 0012](0012-idempotency.md)). A service that is down is a 502, one that does not answer in time a 504, both with problem details.

**Traces start at the gateway.** `traceparent`, `tracestate` and `baggage` from outside are dropped. ASP.NET Core and OpenTelemetry read them before the first middleware runs, so a middleware is too late: `OwnTracesOnly` wraps the `IHttpContextFactory`, one step earlier. The gateway's outgoing calls are traced (`System.Net.Http`), so its span and the service's are one trace.

**The caller's address is passed on, and believed only from the gateway:**

- YARP replaces any `X-Forwarded-For` the caller sent with the address it saw, and adds `X-Forwarded-Proto` and `X-Forwarded-Host`.
- The bank and the service call `UseForwardedHeaders` first in the pipeline, before the rate limiter counts anything, and accept the headers only from `TrustedProxies` (addresses or networks).
- ASP.NET Core trusts its own machine by default; that is cleared. And it trusts **everyone** when the list is empty, so with an empty list the headers are not read at all.
- With `X-Forwarded-Host` a `Location` header names the address the customer used, not the service's.

**The gateway's readiness does not depend on the services.** If it closed when the bank went down, the working `/notifications` would close too.

## Alternatives considered

- **No gateway:** clients learn two addresses; both limitations stay open.
- **A ready-made proxy (Traefik, nginx):** only a configuration file, but its behaviour is hard to test in an integration test, and less of it is ours to explain.
- **The gateway validates tokens:** a request that gets around it could do anything ([ADR 0038](0038-signing-keys-published-with-key-ids.md)).
- **Routes in `appsettings`:** a new public path would be a configuration change.

## Consequences

- Clients know one address. `/internal` and the JWKS are reachable only from inside.
- [ADR 0030](0030-traces-across-the-outbox-and-the-broker.md)'s `traceparent` limitation and [ADR 0032](0032-rate-limits-counted-in-valkey.md)'s proxy limitation are closed.
- **Known limitations:**
  - **No TLS in the gateway itself.** It ends at a load balancer in front of it ([deployment.md](../deployment.md)).
  - **One copy.** It keeps no state and can be multiplied behind a load balancer; `TrustedProxies` works in the gateway too.
  - **No health-based choice of target.** Each service has one address; DNS or a load balancer spreads requests over copies.
  - A target that does not refuse at once makes the 502 wait up to 15 seconds, YARP's connect timeout.
  - The outside trace is dropped, not linked to ours.
