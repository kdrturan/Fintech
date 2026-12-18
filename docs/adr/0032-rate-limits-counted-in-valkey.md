# 0032. Rate limits, counted in Valkey

- **Status:** Accepted
- **Date:** 2026-12-02

## Context

[ADR 0017](0017-identity-with-aspnet-core-identity-and-own-jwts.md) left sign-in open to probing. Anyone who knew a customer's e-mail could lock the customer out for 15 minutes with five wrong passwords. Nothing limited how fast a script, or a stolen token, could move money.

ASP.NET Core's rate limiter keeps its counters in the process's memory. With three instances "10 a minute" becomes 30, and an attacker gains from the load balancer sending each attempt to another instance. A limit that holds across instances needs a shared counter.

## Decision

- **Counters live in Valkey**: the Linux Foundation's fork of Redis, under the BSD licence. It speaks the same protocol to the same client (`StackExchange.Redis`). Redis's move to SSPL and AGPL never comes up. Valkey is used for this and nothing else; caching balances would show customers stale money.
- **Each check is one Lua script.** Valkey runs a script as a single step, so two instances cannot both read "9 of 10" and both let a request through. The script uses Valkey's clock (`TIME`), not the instances' clocks.
  - **Sliding window** (sign-in, register, refresh): a sorted set with one member per attempt. Exact at the edges; a fixed window lets twice the limit through around its boundary.
  - **Token bucket** (money movements, the general limit): a hash of tokens and the last refill. Allows a short burst, such as an app that opens and sends five requests, and keeps the average.
  - Every key expires with its window, so idle callers leave nothing behind.
- **Six policies:**

  | Policy | Limit | Counted per | Without Valkey |
  |---|---|---|---|
  | `login` | 10 / minute | address | refused, 503 |
  | `login-target` | 4 / 15 minutes | e-mail and address together | refused, 503 |
  | `register` | 5 / hour | address | let through |
  | `refresh` | 30 / minute | address | let through |
  | `money` (transfers, deposits) | 30 / minute | customer | let through |
  | `general` (all but `/health`) | 300 / minute | customer, or address | let through |

- **`login-target` stops one attempt short of Identity's lockout (5), and counts an address together with the e-mail.**
  - One address cannot lock a customer out: its fifth attempt never reaches the password.
  - A customer signing in from elsewhere does not wait for whoever is guessing.
  - A successful sign-in clears the counter, so a customer's own typing mistakes do not count against the next sign-in.
  - The lockout still stands for an attack from many addresses; there, protecting the password matters more than a 15-minute wait.
  - The e-mail is in the body, so this limit is checked in the controller. The middleware would have to bind the model a second time to read it. The e-mail is trimmed and upper-cased first.
- **Without Valkey, sign-in fails closed and the rest fails open.** The sign-in limit is the only thing between a guesser and a password: if it cannot count, no attempt is allowed. A customer must still reach their bank, so everything else goes through and `banking.rate_limit.unchecked` shows it.
  - Fail closed answers **503 `rate_limit_unavailable`**, not 429: the caller did nothing wrong.
  - Commands fail fast (`BacklogPolicy.FailFast`) instead of waiting for a connection.
  - Readiness reports Valkey as `Degraded`, not unhealthy ([ADR 0028](0028-health-liveness-and-readiness.md)).
- **A refused request gets 429** with `Retry-After` and `errorCode: rate_limited`, and is counted in `banking.rate_limit.rejected`.
- **Keys hold a hash of the address or e-mail**, the first 16 bytes of its SHA-256, never the value.
- Our own middleware runs after authentication, so it knows the customer.

## Alternatives considered

- **ASP.NET Core's rate limiting middleware:** its limiters are built around queueing locally: a synchronous "can I have it now?", then an asynchronous wait. A limiter backed by Valkey fits that shape badly. What we need is one question to Valkey, a per-policy decision when Valkey does not answer, and a 429 in our own problem details format. That is about a hundred lines.
- **In-memory counters:** limits multiply with the number of instances.
- **Counting sign-in per e-mail only** (as first planned): a stranger's guesses lock the real customer out of the limit as well.
- **Redis:** the same protocol under a licence that changed twice.
- **HMAC instead of a plain hash for keys:** stronger, but one more secret to manage.

## Consequences

- One address cannot guess a customer's password or lock them out; limits hold across instances.
- One more container, in `docker compose` and in the tests. Valkey writes nothing to disk; its counters may be lost on restart.
- **Known limitations:**
  - **An address is a weak signal.** Mobile operators put thousands of users behind one address (CGNAT), and attackers change theirs through proxies. There is no device recognition, CAPTCHA or second factor.
  - **Behind a proxy every caller shares the proxy's address.** Forwarded headers must then be accepted from that proxy alone (`KnownProxies`); accepting them from anyone lets a caller choose its address. *Closed in phase 6:* the gateway passes the caller's address on, and the services believe it only from `TrustedProxies` ([ADR 0043](0043-one-gateway-in-front.md)).
  - **A hash is a pseudonym, not anonymity.** All IPv4 addresses can be hashed in an afternoon. The protection is that keys live one window, and Valkey is closed to the outside and keeps nothing on disk.
  - **One Valkey server:** when it is down, nobody signs in, on purpose. Production needs Sentinel or a managed service. Phase 6 describes Sentinel in [deployment.md](../deployment.md) and does not run it.
  - **Answer timing still tells which e-mails exist** ([ADR 0017](0017-identity-with-aspnet-core-identity-and-own-jwts.md)).
  - Limits are fixed numbers; there is no limit per customer or per segment.
