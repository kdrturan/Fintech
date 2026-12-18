# 0038. Publish the signing keys as a JWKS, and name the key in every token

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

Access tokens are signed with RS256 so that a validator needs only the public key ([ADR 0018](0018-access-and-refresh-tokens.md)). In practice every validator still read `Jwt:SigningKey`, the **private** key, and derived the public half from it. Two problems followed, and both would break once Notifications left the monolith:

- Giving the Notifications service the same setting would give it the power to **issue** tokens, not only to check them.
- There was one key and a token did not say which key signed it. Replacing the key made every issued access token fail at once, with a plain `auth.unauthenticated` rather than `auth.token_expired`, so clients sent their users to the sign-in page ([ADR 0018](0018-access-and-refresh-tokens.md)'s limitation).

## Decision

**Identity publishes the public keys** at `GET /.well-known/jwks.json` (RFC 7517), anonymous, with `Cache-Control: public, max-age=300`.

- The document is written field by field (`kty`, `use`, `alg`, `kid`, `n`, `e`), not by serializing `JsonWebKey`, whose type also has the private fields. A unit test and an integration test compare the field list exactly.
- There is no MediatR request behind it: no use case, only the public part of a setting.

**Every token names its key** in the `kid` header. The key id is the key's RFC 7638 thumbprint, computed from its public half. Nobody writes an id into the settings, so an id can never drift from its key.

**A validator has its keys from one of two places, never both:**

- A host that holds the signing key (`Banking.Api`) validates locally, with the signing key's public half followed by `Jwt:AdditionalPublicKeys`. These extra keys are **public keys only**: the key that will sign next and the one that signed before need no private half.
- A host without it (the Notifications service) sets `Jwt:JwksUrl`. The bearer handler's `ConfigurationManager` reads the JWKS through our own `JwksRetriever` (the handler expects an OpenID Connect discovery document; we are not an OpenID provider, so we do not publish a fake one). It reads again every hour, earlier when a token names an unknown `kid` (at most every 5 minutes), and keeps the last good set when a read fails.
- `http` is accepted for the JWKS only with `Jwt:AllowHttpJwks: true`. Whoever can change the JWKS on its way can add a key of their own and sign any token.
- Every mistake in the `Jwt` section is reported at startup, all together and by setting name: no key and no URL, both, an unreadable key or one under 2048 bits, the same key twice.

**A rotation has three steps**, because instances are deployed one after another:

| Step | Settings | Then |
|---|---|---|
| 1. Publish | `AdditionalPublicKeys:0` = new public key | Wait until every instance runs it, and an hour for JWKS caches |
| 2. Sign | `SigningKey` = new private key, `AdditionalPublicKeys:0` = old public key | New tokens use the new key; old ones stay valid |
| 3. Remove | `SigningKey` only | After the last old token has expired (15 minutes) |

The commands are in the README, under Signing keys.

## Alternatives considered

- **A public key in each service's settings (PEM):** no network call, but a rotation means changing every service's settings at the same moment.
- **The gateway validates and services trust a header:** a request that reaches a service around the gateway could do anything. Not acceptable in a bank.
- **Two steps (sign with the new key at once, keep the old as an extra):** during a rolling deployment an instance that does not know the new key refuses the tokens of one that does. A test shows the 401.
- **The monolith reading its own JWKS over HTTP:** a call to itself at startup, for keys it already holds.
- **Key ids written by hand:** one typing mistake and the published id no longer matches the signing key.

## Consequences

- Only Identity holds the private key. The Notifications service can check a token and cannot make one.
- A key can be replaced without signing anyone out. [ADR 0018](0018-access-and-refresh-tokens.md)'s limitation is closed. Tokens issued before key ids existed are tried against every key, so the deployment that introduced them signed nobody out either.
- The key id is computed in two places: in `Banking.Web` and in Identity, which may not reference it ([ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md)). One test ties them together.
- **Known limitations:**
  - **Rotation is manual.** The key sits in an environment variable or user secrets, not in a KMS or HSM.
  - **A leaked key** is refused by the API as soon as it restarts without it, but a service that reads the JWKS accepts it until its next read, up to an hour. In an emergency that service is restarted too. Refresh tokens are sessions in the database and are not affected.
  - A service that has never read the keys answers 401 to valid tokens. Its readiness says so ([ADR 0042](0042-notifications-as-a-service-of-its-own.md)).
