using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>
/// Looks every <see cref="ReconciliationOptions.Interval"/> whether the day's reconciliation is due and still to do, and
/// runs it. Every instance looks; the advisory lock and the unique day let only one of them run it.
/// </summary>
internal sealed partial class ReconciliationService(
    IServiceScopeFactory scopes,
    ReconciliationMetrics metrics,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<ReconciliationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        // Validated when the application starts.
        var zone = options.Value.Zone()!;
        using var timer = new PeriodicTimer(options.Value.Interval, time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var reconciliation = scope.ServiceProvider.GetRequiredService<LedgerReconciliation>();

                if (ReconciliationSchedule.DueDate(time.GetUtcNow(), zone, options.Value.RunAt) is { } day
                    && await reconciliation.RunAsync(day, stoppingToken) is { } run)
                {
                    Report(run);
                }

                metrics.Latest(await reconciliation.LatestDifferencesAsync(stoppingToken));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Nothing was recorded for the day, so the next look runs it again.
                LogRunFailed(exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Report(ReconciliationRun run)
    {
        if (run.DifferencesFound == 0)
        {
            LogAgrees(run.BusinessDate, run.AccountsChecked, run.EntriesChecked);
            return;
        }

        // A Critical event is always written, so counting first costs nothing that would be thrown away.
        var unbalanced = run.Differences.Count(difference => difference.Kind == DifferenceKind.UnbalancedEntry);
        var mismatched = run.Differences.Count(difference => difference.Kind == DifferenceKind.BalanceMismatch);
        var currencies = run.Differences.Count(difference => difference.Kind == DifferenceKind.BooksOutOfBalance);
        LogDifferences(run.BusinessDate, run.DifferencesFound, unbalanced, mismatched, currencies, run.Id);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ledger reconciliation of {BusinessDate}: {Accounts} account(s) and {Entries} journal entries agree.")]
    private partial void LogAgrees(DateOnly businessDate, int accounts, int entries);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Ledger reconciliation of {BusinessDate} found {Differences} difference(s): {Unbalanced} unbalanced entries, {Mismatched} balances that are not their postings, {Currencies} currencies out of balance. Nothing was corrected; run {RunId} in ledger.reconciliation_differences.")]
    private partial void LogDifferences(DateOnly businessDate, int differences, int unbalanced, int mismatched, int currencies, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A ledger reconciliation run failed.")]
    private partial void LogRunFailed(Exception exception);
}
