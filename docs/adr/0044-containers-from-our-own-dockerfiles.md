# 0044. Run the bank in containers built from our own Dockerfiles, with secrets only from outside

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

Until phase 6 the bank ran on a developer's machine, with `dotnet run` and passwords that are in the repository. To run anywhere else three things were missing:

- **"It works on my machine":** a package holding the program and all it needs.
- **The repository's passwords are public:** a bank started with them anywhere but on a developer's machine is open.
- **Who creates the tables, and when?** The applications may not ([ADR 0033](0033-an-owner-role-and-an-application-role.md)), and migrations are an explicit step ([ADR 0010](0010-persistence-with-ef-core.md)).

The plan was to build images with the SDK (`/t:PublishContainer`, no Dockerfile). We chose to write the Dockerfiles: every step is visible, and that is what most teams use.

## Decision

**A multi-stage Dockerfile per process:** gateway, API, Notifications and `Banking.Ops`.

- The `sdk` stage copies only the `.csproj` files first (`COPY --parents`) and restores, then copies the code and publishes. Packages change once a month and code every day; a changed line does not restore every package again.
- The `aspnet` stage (Alpine) receives only the published output. No SDK, no source, no packages: about 210 to 230 MB per image.
- It runs as a user without rights (`USER $APP_UID`). Compose adds a read-only file system (`/tmp` aside) and no Linux capabilities.
- `.dockerignore` keeps out `bin/`, `obj/`, `.env` and `*.http`. An `.http` file with a real token must not end up in an image.
- Packages are restored inside the layer. Four builds sharing one package cache mount wrote into the same empty folder at once and failed in CI.

**A compose file of its own for deployment,** `deploy/compose.yml`, next to the development one rather than a profile inside it. Development keeps simple passwords and open ports; deployment keeps neither, and both can run side by side.

- **Two networks.** Only the gateway publishes a port, and it is in `front` only. The databases, the broker and Valkey are in `data`. Whoever breaks into the gateway cannot even resolve the name `postgres`.
- **Migrations run in their own container before the applications:** `banking-ops database migrate bank` and `... notifications`, as each database's owner. The container, a developer and the tests run the same code. Applications never migrate: three instances starting at once would all try.
- A container is healthy when `/health/live` answers. With `/health/ready` it would look broken while the database is down, and a restart does not bring a database back.
- HTTPS redirection and HSTS are in the gateway only. The API and the service have no door to the outside.

**Secrets come only from outside:**

- In git there is only `deploy/.env.example`, with empty values. `deploy/new-env.ps1` writes a real `deploy/.env` with random values and refuses to overwrite one that exists: the database knows the old passwords, and the audit log is signed with the old key.
- Values reach a container as environment variables when it starts, never as part of the image.
- **Outside Development the applications refuse the local passwords**, recognised as a password equal to its user name, which is how all of them look in the repository (`LocalCredentials`). The error names the setting, never its value.
- Plain http between processes is refused unless allowed by name (`Upstreams:AllowHttp`, `Jwt:AllowHttpJwks`, `IdentityClient:AllowHttp`).
- `db/init/04-role-passwords.sh` gives the roles their real passwords; without the variables it changes nothing, so development is untouched.

**The teller no longer stops the start** ([ADR 0028](0028-health-liveness-and-readiness.md)'s limitation). With the database unreachable, the application starts and tries again every 5 seconds. A teller password that breaks the rules still stops it: waiting fixes the first, never the second. Npgsql's `IsTransient` tells them apart.

[deployment.md](../deployment.md) gives the order, a new version without closing the bank, every secret and how to replace it, TLS, backups and what to do before real customers. CI builds the four images and runs `deploy/smoke.ps1` against the whole bank in containers.

## Alternatives considered

- **Images from the SDK, no Dockerfile** (the plan): least to maintain, and a Dockerfile is needed again the day something the SDK cannot do is required.
- **Kubernetes manifests with a local cluster (`kind`):** strong on a CV, slow to test on Windows, and the phase would grow.
- **A compose profile in the development file:** the settings of one would break the other.
- **Migrating at startup:** instances race, and the application role may not change tables.
- **A list of known passwords to refuse:** a new one would be forgotten.

## Consequences

- One command starts the whole bank, and CI proves on every push that it does.
- [ADR 0033](0033-an-owner-role-and-an-application-role.md)'s "passwords are local defaults" and [ADR 0028](0028-health-liveness-and-readiness.md)'s teller limitation are closed.
- **Known limitations:**
  - **One of everything.** A lost machine closes the bank, and compose replaces a container with some seconds of failed requests. The zero-downtime steps are written down, not tried.
  - **No TLS:** something in front of the gateway ends it. Without `HTTPS_PORT` the gateway logs a warning at startup.
  - **An environment variable is not quite secret:** whoever may run `docker inspect` reads it. Production needs a secret store.
  - The password check finds only "same as the user name"; `123456` passes.
  - Valkey Sentinel is described, not tried. There is no command to publish an event again if RabbitMQ loses its data; events stay in the outbox for 7 days.
