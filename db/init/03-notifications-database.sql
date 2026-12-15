-- The Notifications service's own database, on the same server (faz-6-kararlar §3). Run with psql as a superuser, from
-- any database. Safe to run again.
SELECT 'CREATE DATABASE banking_notifications'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'banking_notifications')\gexec

\connect banking_notifications
\ir notifications/privileges.sql
