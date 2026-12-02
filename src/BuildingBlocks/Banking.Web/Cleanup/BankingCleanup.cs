using Banking.SharedKernel.Cleanup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Web.Cleanup;

public static class BankingCleanup
{
    /// <summary>The settings and the loop. The jobs come from the modules, which register their own.</summary>
    public static IServiceCollection AddBankingCleanup(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CleanupOptions>()
            .Bind(configuration.GetSection(CleanupOptions.SectionName))
            .Validate(cleanup => cleanup.Interval > TimeSpan.Zero, "Cleanup:Interval must be positive.")
            .Validate(cleanup => cleanup.BatchSize is > 0 and <= CleanupOptions.MaxBatchSize, $"Cleanup:BatchSize must be between 1 and {CleanupOptions.MaxBatchSize}.")
            .Validate(cleanup => cleanup.OutboxRetention > TimeSpan.Zero, "Cleanup:OutboxRetention must be positive.")
            .Validate(cleanup => cleanup.InboxRetention > TimeSpan.Zero, "Cleanup:InboxRetention must be positive.")
            .Validate(cleanup => cleanup.IdempotencyRetention > TimeSpan.Zero, "Cleanup:IdempotencyRetention must be positive.")
            .Validate(cleanup => cleanup.AbandonedIdempotencyAfter > TimeSpan.Zero, "Cleanup:AbandonedIdempotencyAfter must be positive.")
            .Validate(cleanup => cleanup.SessionRetention > TimeSpan.Zero, "Cleanup:SessionRetention must be positive.")
            .ValidateOnStart();

        services.AddSingleton<CleanupRunner>();
        services.AddHostedService<CleanupService>();
        return services;
    }
}

/// <summary>One round over every module's cleanup jobs, each batch in a scope of its own.</summary>
public sealed partial class CleanupRunner(
    IServiceScopeFactory scopes,
    IOptions<CleanupOptions> options,
    TimeProvider time,
    ILogger<CleanupRunner> logger)
{
    /// <returns>How many rows each job removed, by its name.</returns>
    public async Task<IReadOnlyDictionary<string, int>> RunOnceAsync(CancellationToken cancellationToken)
    {
        List<string> names;
        await using (var listing = scopes.CreateAsyncScope())
        {
            names = [.. listing.ServiceProvider.GetServices<ICleanupJob>().Select(job => job.Name)];
        }

        var removed = new Dictionary<string, int>();
        foreach (var name in names)
        {
            try
            {
                removed[name] = await RunJobAsync(name, cancellationToken);
                if (removed[name] > 0)
                {
                    LogRemoved(name, removed[name]);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One table that cannot be cleaned must not keep the others from being cleaned.
                LogFailed(name, exception);
            }
        }

        return removed;
    }

    private async Task<int> RunJobAsync(string name, CancellationToken cancellationToken)
    {
        var total = 0;
        int deleted;
        do
        {
            // A scope per batch: a fresh DbContext, and each batch a short transaction of its own.
            await using var scope = scopes.CreateAsyncScope();
            var job = scope.ServiceProvider.GetServices<ICleanupJob>().Single(candidate => candidate.Name == name);
            deleted = await job.DeleteBatchAsync(time.GetUtcNow(), options.Value.BatchSize, cancellationToken);
            total += deleted;
        }
        while (deleted == options.Value.BatchSize);

        return total;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cleanup removed {Count} row(s) from {Table}.")]
    private partial void LogRemoved(string table, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cleanup of {Table} failed.")]
    private partial void LogFailed(string table, Exception exception);
}

/// <summary>Runs <see cref="CleanupRunner"/> every <see cref="CleanupOptions.Interval"/> for the lifetime of the application.</summary>
internal sealed partial class CleanupService(
    CleanupRunner runner,
    IOptions<CleanupOptions> options,
    TimeProvider time,
    ILogger<CleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await runner.RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogRoundFailed(exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A cleanup round failed.")]
    private partial void LogRoundFailed(Exception exception);
}
