# 0036. Daily ledger reconciliation: one snapshot, once a day, nothing corrected

- **Status:** Accepted
- **Date:** 2026-12-08

## Context

[ADR 0009](0009-double-entry-ledger-model.md) stores each account's balance, so it can be read quickly and locked. The postings stay the source of truth. Until now the two were never compared. If a bug, or a person, changed a balance without a posting, nobody would notice.

Reconciliation is banking's oldest control: do two sources give the same number? Its rule is older still: **it never corrects anything.** It records the difference, raises the alarm, and a person looks. An automatic correction erases the error together with its trace.

## Decision

- **Three checks, per currency:**
  1. **Every journal entry is balanced:** its debits equal its credits.
  2. **Every stored balance is the signed sum of its account's postings.**
  3. **The books balance:** accounts that grow with debits (assets, expenses) hold as much as those that grow with credits (liabilities, income). The plan said "all balances sum to zero". With stored balances that is false: after a deposit of 100, cash is +100 and the customer's account is +100.
  - The sign comes from the domain's own rule (`Account.EffectOf`), asked once per account; the SQL holds no second copy of "assets grow with debits".
  - Checks 1 and 2 see different things. A balance changed without a posting is found by checks 2 and 3; a posting changed afterwards is found by checks 1 and 2. Check 3 adds nothing if 1 and 2 are clean. It is still kept: it is the trial balance an auditor looks at first, and a second guard against a mistake in the reconciliation itself.
- **One snapshot.** Accounts are read 1000 at a time, inside one `REPEATABLE READ` transaction. Money that moves during the run is seen entirely or not at all. Under `READ COMMITTED` a deposit between two batches looked like a difference, and a test makes it happen. PostgreSQL readers do not block writers, so transfers go on during the run.
- **Once a day, whatever the number of instances.** Every instance looks every minute whether the day is due: 02:00 `Europe/Istanbul` (`Reconciliation:RunAt`, `TimeZone`). The schedule is a pure function, tested at the hour's edge in UTC. Three layers make one instance run it:
  1. **A PostgreSQL session advisory lock**, tried without waiting before the transaction begins, and let go of in a `finally`. The snapshot is therefore taken after the lock, and an instance that gets the lock sees the run of the one that let it go.
     - The lock was first taken inside the transaction, by the statement that also fixed the snapshot. A run committed between the two was invisible, and the second instance reconciled the day again. CI caught it (`23505`); a test now sets the race up deterministically.
     - A session lock outlives the transaction. Npgsql's `DISCARD ALL` would release it when the connection returns to the pool, but that can be switched off (`No Reset On Close`), so the unlock is explicit. A test runs without the reset.
  2. **"Already reconciled today?"** is checked inside the snapshot. An instance that finds the day done reads nothing. Tests count the queries, not just the results: without these two layers every instance would read the whole ledger every minute after 02:00, and the unique day alone would only refuse its result.
  3. **A unique business date** is the last guard.
- **What it found is kept:**
  - `ledger.reconciliation_runs`: the day, start, end, and how many accounts, entries and differences.
  - `ledger.reconciliation_differences`: one row per difference.
  - Both are written in the run's transaction. A process that dies mid-run writes nothing and loses its lock with its connection; the next look runs it again.
  - The application may add to these tables and read them, never change or remove them ([ADR 0033](0033-an-owner-role-and-an-application-role.md)). A record the application can delete is no evidence: whatever caused the difference could remove its trace.
- **A difference is logged as critical** with the run's id and counts. The accounts are in the table, not the log. `banking.reconciliation.differences` shows the latest run's count. Every instance reads it from the database, so it survives restarts and does not depend on which instance ran. It has no value before the first run ([ADR 0031](0031-what-the-bank-measures.md)).
- **A day missed while the application was down is run when it comes back that same day.** A whole day missed is not run afterwards: a run reads the ledger as it is now and cannot reproduce a past day.
- A `BackgroundService`, like the recovery job. [ADR 0014](0014-synchronous-transfers-and-recovery.md) left Hangfire or Quartz.NET to be reconsidered here. One daily job with an advisory lock did not need a scheduler's tables and dashboard.

## Alternatives considered

- **Correcting differences automatically:** removes the evidence along with the error.
- **`READ COMMITTED` with batches:** reports differences that are only money moving.
- **One query over the whole ledger:** no batches, but one result set as large as the ledger.
- **Only the unique day:** correct results, but a full read of the ledger by every instance every minute.
- **A transaction-level advisory lock:** what CI showed racing with the snapshot.
- **Hangfire or Quartz.NET:** a scheduler's tables and dependency for one job.

## Consequences

- A balance that drifts from its postings is found within a day and kept as evidence. The roles stop the application from erasing it.
- The run holds one long read transaction.
- **Known limitations:**
  - **A long transaction holds back VACUUM** for its duration. On a large ledger the run belongs on a read replica.
  - The number of differences recorded has no limit; a systematic bug could write thousands. The alarm fires at the first.
  - **Nothing says the job did not run.** Only the missing information log shows it. A "time since the last run" metric would. *Closed in phase 6:* `banking.reconciliation.last_run_timestamp`, and an alarm after 26 hours ([ADR 0046](0046-alarms-in-prometheus-tested-like-code.md)).
  - A missed day is not run afterwards.
