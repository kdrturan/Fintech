-- What the bank's two roles may do in its database. Run as a superuser in the bank's database, before its first
-- migration. Safe to run again.

-- The owner creates the module schemas; the application only connects. Nobody else does: the Notifications service has a
-- database of its own (03-notifications-database.sql).
DO $$
BEGIN
    -- PostgreSQL lets every role connect to every database unless told otherwise.
    EXECUTE format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', current_database());
    EXECUTE format('GRANT CONNECT, CREATE ON DATABASE %I TO banking_owner', current_database());
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO banking_app', current_database());
END
$$;

-- Whatever the owner creates from now on, by migrations, the application may use: schemas, and the rows of every
-- table. Not the tables themselves: no ALTER, DROP, TRUNCATE or trigger, which only an owner may do.
-- No grant on sequences: the tables number their rows with identity columns, whose sequences need none. A serial
-- column would; add USAGE ON SEQUENCES then.
ALTER DEFAULT PRIVILEGES FOR ROLE banking_owner GRANT USAGE ON SCHEMAS TO banking_app;
ALTER DEFAULT PRIVILEGES FOR ROLE banking_owner GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO banking_app;
