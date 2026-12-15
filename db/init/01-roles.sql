-- Two roles for each database (faz-5-kararlar §7, faz-6-kararlar §3). Roles belong to the whole server and carry
-- passwords, so they are created here, once per server, and not in a migration. Run as a superuser. Safe to run again.
--
-- banking_owner, notifications_owner: own the schemas and tables of their database. Only migrations connect as them.
-- banking_app, notifications_app:     what the applications connect as. Work with rows; cannot create, change or drop
--                                     anything, and on audit.records may only add and read (RestrictAuditRecords).
--
-- The passwords are the local defaults of docker-compose.yml. Anywhere else, set real ones afterwards:
--   ALTER ROLE banking_app PASSWORD '...';
DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'banking_owner') THEN
        CREATE ROLE banking_owner LOGIN PASSWORD 'banking_owner';
    END IF;

    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'banking_app') THEN
        CREATE ROLE banking_app LOGIN PASSWORD 'banking_app';
    END IF;

    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'notifications_owner') THEN
        CREATE ROLE notifications_owner LOGIN PASSWORD 'notifications_owner';
    END IF;

    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'notifications_app') THEN
        CREATE ROLE notifications_app LOGIN PASSWORD 'notifications_app';
    END IF;
END
$$;
