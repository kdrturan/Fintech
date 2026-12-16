#!/bin/sh
# Gives the roles of 01-roles.sql real passwords, from the environment: BANKING_OWNER_PASSWORD, BANKING_APP_PASSWORD,
# NOTIFICATIONS_OWNER_PASSWORD, NOTIFICATIONS_APP_PASSWORD. A role without one keeps the local default, which the
# applications refuse outside Development. Runs with the other scripts on a fresh volume; run it again to change a
# password. psql reads the values from the environment itself, so they appear on no command line.
for role in BANKING_OWNER BANKING_APP NOTIFICATIONS_OWNER NOTIFICATIONS_APP; do
    if [ -n "$(printenv "${role}_PASSWORD")" ]; then
        psql --username "$POSTGRES_USER" --dbname "${POSTGRES_DB:-$POSTGRES_USER}" --quiet --set ON_ERROR_STOP=1 \
            --set role="$(echo "$role" | tr '[:upper:]' '[:lower:]')" <<SQL || return 1 2>/dev/null || exit 1
\getenv password ${role}_PASSWORD
ALTER ROLE :"role" PASSWORD :'password';
SQL
    fi
done
