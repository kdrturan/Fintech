using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Banking.Modules.Identity.Infrastructure.Users;

/// <summary>
/// Creates the teller named in the configuration, because registration never grants that role. An existing user is
/// never promoted: anyone can register an address as a customer, and whoever registers the teller's address first must
/// not be handed the counter.
/// <para>
/// The first attempt is made before the application takes requests. If the database cannot be reached then, the
/// application starts all the same and the teller is created once it can: without the database nothing works, but
/// stopping would turn a short outage into a crash loop (readiness already keeps requests away). A mistake in the
/// settings, such as a password the policy refuses, still stops it.
/// </para>
/// </summary>
internal sealed partial class TellerSeeder(
    IServiceScopeFactory scopes,
    IOptions<SeedTellerOptions> options,
    TimeProvider time,
    ILogger<TellerSeeder> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.IsConfigured && !await TrySeedAsync(cancellationToken))
        {
            await base.StartAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do
        {
            await Task.Delay(options.Value.RetryDelay, time, stoppingToken);
        }
        while (!await TrySeedAsync(stoppingToken));
    }

    /// <returns>False if the database could not be reached.</returns>
    private async Task<bool> TrySeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await ExistsAsync())
            {
                await CreateAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception exception) when (IsUnreachable(exception))
        {
            LogUnreachable(options.Value.RetryDelay, exception);
            return false;
        }
    }

    /// <summary>EF Core wraps what Npgsql throws. Npgsql knows what may pass by itself: no connection, a server still starting.</summary>
    private static bool IsUnreachable(Exception? exception) =>
        exception is not null && (exception is NpgsqlException { IsTransient: true } || IsUnreachable(exception.InnerException));

    private async Task<bool> ExistsAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();

        var existing = await users.FindByEmailAsync(options.Value.Email);
        if (existing is null)
        {
            return false;
        }

        if (!await users.IsInRoleAsync(existing, IdentityRoles.Teller))
        {
            LogNotPromoted(existing.Id);
        }

        return true;
    }

    private async Task CreateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var teller = new User { UserName = options.Value.Email, Email = options.Value.Email };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            ThrowIfFailed(await users.CreateAsync(teller, options.Value.Password));
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another instance, or a registration, took the address after our check. Look again, do not promote.
            await transaction.RollbackAsync(cancellationToken);
            await ExistsAsync();
            return;
        }

        ThrowIfFailed(await users.AddToRoleAsync(teller, IdentityRoles.Teller));
        await transaction.CommitAsync(cancellationToken);
        LogCreated(teller.Id);
    }

    private static void ThrowIfFailed(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"The teller in {SeedTellerOptions.SectionName} could not be created: {string.Join(" ", result.Errors.Select(error => error.Description))}");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The configured teller could not be created: the database cannot be reached. Trying again in {Delay}.")]
    private partial void LogUnreachable(TimeSpan delay, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the configured teller, user {UserId}.")]
    private partial void LogCreated(Guid userId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The configured teller's address belongs to user {UserId}, who is not a teller. The user was not promoted.")]
    private partial void LogNotPromoted(Guid userId);
}
