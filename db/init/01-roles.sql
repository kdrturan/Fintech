-- The two roles of faz-5-kararlar §7. Roles belong to the whole server and carry passwords, so they are created here,
-- once per server, and not in a migration. Run as a superuser. Safe to run again.
--
-- banking_owner: owns the module schemas and their tables. Only migrations connect as it.
-- banking_app:   what the application connects as. Works with rows; cannot create, change or drop anything, and on
--                audit.records may only add and read (migration RestrictAuditRecords).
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
END
$$;
