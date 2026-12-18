using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Banking.Messaging;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Web.Health;
using Banking.Web.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// The alarms in deploy/prometheus/rules.yml against the applications. promtool proves that a rule does what it should
/// with the numbers it is given; here, that there are such numbers. A metric renamed in the code would leave an alarm
/// that can never go off, and nothing would say so.
/// </summary>
public sealed partial class AlertRulesTests(NotificationsServiceFactory service) : IClassFixture<NotificationsServiceFactory>
{
    private static readonly string[] Labels =
        [MessagingMetrics.ModuleTag, HealthMetrics.CheckTag, MessagingMetrics.ConsumerTag, RateLimitMetrics.PolicyTag];

    private static string Rules { get; } = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "alerts", "rules.yml"));

    private static string Handbook { get; } = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "alerts", "alerts.md"));

    [Fact]
    public void Every_metric_an_alarm_looks_at_is_one_the_bank_has()
    {
        var measured = MetersOf(service.Bank.Services).Concat(MetersOf(service.Services)).ToHashSet(StringComparer.Ordinal);
        var known = measured.Concat(Labels.Select(label => label.Replace('.', '_'))).ToHashSet(StringComparer.Ordinal);

        var used = Expressions().SelectMany(expression => OwnName().Matches(expression)).Select(match => match.Value).Distinct().ToArray();

        used.Length.ShouldBeGreaterThan(10);
        used.Where(name => !known.Contains(name)).ShouldBeEmpty();
    }

    [Fact]
    public void Every_check_an_alarm_names_is_one_an_instance_runs()
    {
        var checks = new[] { service.Bank.Services, service.Services }
            .SelectMany(services => services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>().Value.Registrations)
            .Select(registration => registration.Name)
            .ToHashSet(StringComparer.Ordinal);

        var named = Expressions()
            .SelectMany(expression => NamedChecks().Matches(expression))
            .SelectMany(match => match.Groups["names"].Value.Split('|'))
            .ToHashSet(StringComparer.Ordinal);

        // Both ways: a new dependency needs an alarm too.
        named.ShouldBe(checks, ignoreOrder: true);
    }

    [Fact]
    public void Every_alarm_says_what_to_do()
    {
        var alarms = Alarm().Matches(Rules).Select(match => match.Groups["name"].Value).ToArray();
        var sections = Section().Matches(Handbook).Select(match => match.Groups["name"].Value).ToArray();

        sections.ShouldBe(alarms, ignoreOrder: true);
        foreach (var alarm in alarms)
        {
            // GitHub makes the anchor of a heading from its text in lower case.
            Rules.ShouldContain($"runbook: docs/alerts.md#{alarm.ToLowerInvariant()}\n");
        }
    }

    /// <summary>The rules without their comments and texts: only there does a name have to be a metric.</summary>
    private static IEnumerable<string> Expressions() =>
        Expression().Matches(Rules).Select(match => match.Groups["promql"].Value);

    /// <summary>
    /// What one host measures under Banking.*, as Prometheus spells it when it takes OTLP: dots become underscores, a unit
    /// in seconds is added to the name, and a counter ends in _total.
    /// </summary>
    private static List<string> MetersOf(IServiceProvider services)
    {
        // Made when first asked for, which the application does in its own time.
        foreach (var metrics in new[]
                 {
                     typeof(MessagingMetrics), typeof(TransferMetrics), typeof(ReconciliationMetrics), typeof(AuditMetrics),
                     typeof(NotificationMetrics), typeof(RateLimitMetrics), typeof(Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheckPublisher),
                 })
        {
            services.GetService(metrics);
        }

        var factory = services.GetRequiredService<IMeterFactory>();
        var names = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Scope == factory && instrument.Meter.Name.StartsWith("Banking.", StringComparison.Ordinal))
            {
                var name = instrument.Name.Replace('.', '_') + (instrument.Unit == "s" ? "_seconds" : string.Empty);
                names.Add(instrument is Counter<long> ? name + "_total" : name);
            }
        };
        listener.Start();
        return names;
    }

    [GeneratedRegex(@"\bbanking_\w+")]
    private static partial Regex OwnName();

    [GeneratedRegex(@"banking_health_check=~?""(?<names>[^""]+)""")]
    private static partial Regex NamedChecks();

    [GeneratedRegex(@"^\s+- alert: (?<name>\w+)$", RegexOptions.Multiline)]
    private static partial Regex Alarm();

    [GeneratedRegex(@"^### (?<name>\w+)$", RegexOptions.Multiline)]
    private static partial Regex Section();

    [GeneratedRegex(@"^\s+expr: (?<promql>.+?)(?=^\s+(?:for|labels):)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Expression();
}
