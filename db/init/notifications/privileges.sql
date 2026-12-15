-- What the Notifications service's two roles may do in its database: the same as 02-privileges.sql does for the bank's.
-- Run as a superuser in that database, before its first migration. Safe to run again.
DO $$
BEGIN
    -- PostgreSQL lets every role connect to every database unless told otherwise.
    EXECUTE format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', current_database());
    EXECUTE format('GRANT CONNECT, CREATE ON DATABASE %I TO notifications_owner', current_database());
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO notifications_app', current_database());
END
$$;

ALTER DEFAULT PRIVILEGES FOR ROLE notifications_owner GRANT USAGE ON SCHEMAS TO notifications_app;
ALTER DEFAULT PRIVILEGES FOR ROLE notifications_owner GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO notifications_app;
