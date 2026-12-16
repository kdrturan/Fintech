# Moving Notifications out of a running bank

Until phase 6 Notifications ran inside `Banking.Api`, in the `notifications` schema of the `banking` database. It now runs as `Banking.Notifications.Service` with a database of its own. A new installation needs none of this: `db/init` and the migrations set it up. These steps are for a bank that already has notifications.

**Why nothing is lost.** The service reads the queue the monolith read, `banking.events.notifications`. The queue is durable and stays bound to the events while nobody reads it, so between step 2 and step 5 it only grows. The bank keeps working meanwhile; customers hear about their money a little later.

**Why nothing is told twice.** The inbox moves with the notifications. A message the monolith handled and the broker delivers again is recognised by the service. Likewise an e-mail already sent stays marked as sent.

`MoveNotificationsTests` runs these steps, with the same script, against a real PostgreSQL and RabbitMQ.

## Steps

The commands are for the PostgreSQL of `docker compose`, with its local names. Elsewhere, run the same scripts with `psql` and give the script connection strings of your own. A container that already exists gets the new mounts with `docker compose up -d`.

1. **Create the database and its roles.** Every script is safe to run again. Outside development, give the two new roles real passwords: `04-role-passwords.sh` in the same directory sets them from the environment ([deployment.md](deployment.md#replacing-a-secret)), and the applications refuse the local ones.

   ```bash
   docker compose exec postgres psql -U banking -d banking -f /docker-entrypoint-initdb.d/01-roles.sql
   docker compose exec postgres psql -U banking -d banking -f /docker-entrypoint-initdb.d/02-privileges.sql
   docker compose exec postgres psql -U banking -d banking -f /docker-entrypoint-initdb.d/03-notifications-database.sql
   ```

2. **Stop the old API, every instance of it**, and start the new one. The new API has no Notifications in it. An old instance still running would go on reading the queue and writing to the old schema, and what it writes after step 3 would be left behind.

3. **Copy the rows.** One transaction: all of it or nothing. It fails if the target already has the schema, so running it twice harms nothing. It prints the counts of both sides; they must be equal. **Do not run the migrations on the new database before this:** they would create the schema, and the copy brings its migration history along.

   ```bash
   docker compose exec postgres sh /usr/local/bin/move-notifications.sh "dbname=banking user=banking" "dbname=banking_notifications user=notifications_owner"
   ```

4. **Configure the service:** its connection strings, `Jwt:JwksUrl`, `IdentityClient` with the client secret the API had until now, and `Smtp` (README). Remove `IdentityClient` and `Smtp` from the API.

5. **Start the service.** It is ready once it has read the API's keys (`GET /health/ready`). `banking.events.notifications` empties, and the e-mails that waited go out.

6. **Remove the old schema** once you are content, as `banking_owner` in the `banking` database. Until then it is the way back.

   ```sql
   DROP SCHEMA notifications CASCADE;
   ```

## Going back

Before step 5: stop the new API and start the old one; its schema is untouched and the queue has kept everything. After step 5 the service has written rows the old schema does not have, and sent e-mails it does not know of; going back would send those still waiting there a second time. Fix forward instead: stop the service, and the queue waits for it again.
