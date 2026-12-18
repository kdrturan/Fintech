# 0033. Database roles: an owner for migrations, an application role that only works with rows

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

The API connected as the owner of every table. Whoever made it run SQL (an injection, a library flaw, a stolen connection string) could:

- drop a table;
- switch the audit triggers off and change records (measured in phase 4, [ADR 0026](0026-audit-log-fed-by-events.md));
- change the schema.

Least privilege: each part gets what its job needs. The API's job is reading and writing rows.

## Decision

- **Two roles:**
  - **`banking_owner`** owns the schemas and tables. Only migrations connect as it, with `dotnet ef database update --connection`.
  - **`banking_app`** is what the API connects as: `SELECT`, `INSERT`, `UPDATE` and `DELETE` on rows. It has no `TRUNCATE`, `REFERENCES` or `TRIGGER`. `ALTER`, `DROP` and disabling triggers belong to the owner alone, so it cannot do them.
- **Roles are created by scripts, not migrations** (`db/init`). Roles belong to the server, not to one database, and they carry passwords, which must not enter the repository with the migrations.
  - `01-roles.sql` runs once per server and can be run again.
  - `02-privileges.sql` runs in every database, test databases included. Database grants (`CONNECT`, `CREATE`) are not copied from a template database. Measured: a test that created a schema failed without it.
  - `docker compose` runs both on a fresh volume; the test fixture runs them too.
- **Default privileges** (`ALTER DEFAULT PRIVILEGES FOR ROLE banking_owner ...`): every table the owner creates is open to `banking_app` without a `GRANT` in each migration. A test lists every table the owner has and checks the application's privileges on each. A new table without them breaks it.
- **Audit records may only be added and read.** A migration revokes `UPDATE`, `DELETE` and `TRUNCATE` on `audit.records` from `banking_app`. The records now have two independent locks:

  | Who tries | Privilege | Trigger ([ADR 0026](0026-audit-log-fed-by-events.md)) | Result |
  |---|---|---|---|
  | The application | refused (`42501`) | not reached | refused |
  | The owner | passes | refuses | refused |
  | The owner, triggers switched off | passes | off | changed, and the hash chain ([ADR 0027](0027-audit-hash-chain-with-a-key-outside-the-database.md)) shows it |

  The migration revokes only if the role exists, so a database set up without `db/init` still migrates.
- **No grant that nothing needs.** A default grant on sequences was removed after a mutation showed no test needed it: identity columns need only `INSERT` on the table.
- **Tests connect as `banking_app`.** Every test then shows the application needs nothing more. Tests that break things on purpose (renaming a table, adding a trigger, rewriting an audit record) run as the owner. Before, they did it through the application's own connection, which proved the application could do it too.
- Migrations must run as the owner, not as a superuser. Measured: tables a superuser creates belong to it, the owner's default privileges never apply, and the application can reach none of them.

## Alternatives considered

- **A role per module** (`ledger_app` only on `ledger`, and so on): the database would enforce the module boundaries of [ADR 0003](0003-modular-monolith-with-ledger-as-posting-engine.md). But that means six roles, six connection strings and six pools. The architecture tests already guard the boundaries. It belongs with extracting services (phase 6).
- **Grants in every migration:** easy to forget; default privileges make it unnecessary.
- **Roles in a migration:** passwords in the repository, and server-wide objects managed per database.

## Consequences

- The API cannot drop, alter or truncate a table, or switch the audit triggers off, whatever SQL it is made to run. "Migrations never run at startup" ([ADR 0010](0010-persistence-with-ef-core.md)) is now enforced by the database too.
- The reconciliation tables use the same pattern as the audit records ([ADR 0036](0036-daily-ledger-reconciliation.md)).
- Setting up a database needs one more step, and a volume from before this change needs `docker compose down -v`, or the scripts run by hand and the tables handed over.
- **Known limitations:**
  - **Modules can read each other's tables.** There is one application role; the architecture tests guard the boundary. *Closed in phase 6 for Notifications,* which has a database and roles of its own ([ADR 0042](0042-notifications-as-a-service-of-its-own.md)). The modules left in the monolith still share one role.
  - **Passwords are local defaults.** In production they come from a secret store, or better, short-lived credentials (Vault's database secrets, cloud IAM sign-in). *Closed in phase 6:* outside Development the applications refuse them, and deployment reads every password from outside the repository ([ADR 0044](0044-containers-from-our-own-dockerfiles.md)). A secret store is still to come.
  - The migrations history tables are open to the application by the default privileges. It never writes there; a `REVOKE` would close it.
