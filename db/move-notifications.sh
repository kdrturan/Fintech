#!/bin/sh
# Copies the notifications schema out of the bank's database into the Notifications service's own (6.4), once: its rows,
# the inbox that recognises messages already handled, and the migration history. The whole order of the move is in
# docs/move-notifications.md; nothing may write to the schema while this runs.
#
# usage: move-notifications.sh <source> <target>
#   source  connection string of the bank's database, as a role that may read the schema
#   target  connection string of the service's database, as notifications_owner: it will own what is created
#
# All or nothing: the copy is one transaction, and fails if the target already has the schema. The source is only read.
set -eu

source_database=$1
target_database=$2

# Customers' notifications: only this user may read the file, and it does not outlive the script.
umask 077
dump=$(mktemp)
trap 'rm -f "$dump"' EXIT

# Without owners and privileges: the target's default privileges give the rows to notifications_app.
pg_dump --dbname="$source_database" --schema=notifications --no-owner --no-privileges --format=custom --file="$dump"
pg_restore --dbname="$target_database" --no-owner --no-privileges --single-transaction --exit-on-error "$dump"

count="SELECT (SELECT count(*) FROM notifications.notifications) || ' notification(s), ' || (SELECT count(*) FROM notifications.inbox) || ' inbox row(s)'"
echo "source: $(psql "$source_database" -Atc "$count")"
echo "target: $(psql "$target_database" -Atc "$count")"
