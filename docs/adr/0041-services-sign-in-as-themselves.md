# 0041. Services sign in as themselves: client credentials, an audience of their own

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The delivery worker asks Identity for an address ([ADR 0040](0040-the-address-is-asked-for-when-sending.md)). It runs in the background, with no customer signed in, so it cannot ask with a customer's token. It cannot ask with no identity at all either: then anyone could read anyone's address. It has to ask **as itself**, the way a branch employee opens a customer file with their own staff card, which opens only the doors their work needs.

Tokens for customers and for services come from the same Identity, signed with the same key. A service token presented to `GET /accounts` would pass validation unless something told them apart.

## Decision

**OAuth 2.0 client credentials** (RFC 6749 §4.4): `POST /internal/oauth/token` with `Authorization: Basic` (id and secret, form-url-encoded first, as §2.3.1 requires) and `grant_type=client_credentials`.

- **Clients are configured**, not stored: `ServiceClients:notifications` with its `Scopes` and `SecretHashes`. There are as many clients as services, and they change with a deployment.
- **Identity keeps only the SHA-256 of a secret**, compared with `CryptographicOperations.FixedTimeEquals`. Passwords need a slow hash because people choose weak ones; a secret is 32 random bytes nobody can guess, and a fast hash is enough.
- `SecretHashes` is a list, so a secret is replaced like a signing key: add the new hash, give the service the new secret, remove the old hash.
- **Checks in order: the client, then the grant type, then the scope.** A caller we do not know learns nothing, not even which grants exist. An unknown client and a wrong secret get the same answer. A client may ask for fewer scopes than it has, never more.
- Errors follow OAuth's own format (`{"error":"invalid_client"}`), not problem details, so any OAuth library reads them. It is the one exception in the API, on purpose.
- **The token lives 5 minutes** and has no refresh token (§4.4.3): the service asks again whenever it needs to. Its claims follow RFC 9068: `sub` and `client_id` are the client, `scope` is one space-separated text, there is no role.

**Two audiences, two schemes**, so each kind of token opens only its own doors:

| Token | `aud` | Accepted by | Elsewhere |
|---|---|---|---|
| Customer or teller | `banking-api` | The default `Bearer` scheme | 401 on `/internal` |
| Service | `banking-internal` (`Jwt:ServiceAudience`) | The `Service` scheme, on endpoints with `[ServiceScope(...)]` | 401 on customer endpoints |

The application does not start if the two audiences are the same. A missing scope is 403.

**The service keeps its token** in `ServiceTokenSource`, about a hundred lines of our own: one cached token, renewed a minute before it ends, behind a `SemaphoreSlim` with a second look after the lock, so eight requests at once make one token request. A `DelegatingHandler` adds it to the address requests; the token request itself goes through a client without that handler, or asking for a token would ask for a token.

## Alternatives considered

- **One audience for every token:** a service token reaches customer endpoints, `User.GetUserId()` fails on `sub = "notifications"` with a 500, and a service whose name looked like a user id could act as that customer.
- **Clients in a database table with an admin API:** what a bank that opens clients to partners would choose. For services of our own, settings are enough.
- **A token library (`Duende.AccessTokenManagement`):** works, and hides the parts this project wants to show.

## Consequences

- A service can be given exactly what it needs and nothing more, and a stolen service secret cannot act as a customer.
- The token endpoint is the only POST outside `auth/` without an Idempotency-Key. The test that guards that rule had to name it as an exception: two tokens are harmless.
- **Known limitations:**
  - **A service token cannot be revoked.** It lives 5 minutes. If a secret leaks: remove its hash, give a new secret, and old tokens work at most 5 more minutes.
  - **Whether a client name exists can be timed** (an unknown name skips the hash comparison). Client names are not secret; the secret comparison takes the same time.
  - Since [ADR 0043](0043-one-gateway-in-front.md) `/internal` is not reachable from outside. Before it, the token was its only protection.
