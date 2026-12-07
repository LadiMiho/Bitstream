using System.Globalization;
using System.Text.Json;
using Bitstream.Application.Abstractions.Persistence;
using Bitstream.Application.Abstractions.Time;
using Bitstream.Application.Services.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bitstream.Application.Services.Security;

/// <summary>Checks the security rules once and raises the alerts that are due.</summary>
public interface ISecurityAlertService
{
    /// <summary>Returns how many alerts were raised.</summary>
    Task<int> RunAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Looks for unusual activity in the audit log (security requirement: abnormal usage is logged
/// and alerted) and alerts every active Administrator. Each rule of
/// <see cref="SecurityAlertOptions"/> counts certain audit entries within its window, per user,
/// per IP address or overall; reaching the threshold raises an alert, unless the same rule already
/// alerted for the same subject within the cooldown. The audit log is the only state, so the
/// check survives restarts and sees what both hosts recorded.
/// </summary>
public sealed class SecurityAlertService : ISecurityAlertService
{
    public const string AlertActionPrefix = "Security.Alert.";

    /// <summary>Audit EntityType of an alert, and the bell notification's entity type.</summary>
    public const string AlertEntityType = "SecurityAlert";

    /// <summary>Recorded (at most once a minute per user or address) when a request is refused with 429.</summary>
    public const string RateLimitedAction = "Security.RateLimited";

    /// <summary>Recorded (at most once a minute per address) when a CRM inbound call has a missing or wrong API key.</summary>
    public const string InvalidApiKeyAction = "Security.ApiKey.Rejected";

    /// <summary>Event id of the warning logged for every alert, for the log collector or SIEM.</summary>
    public static readonly EventId AlertEventId = new(9100, "SecurityAlert");

    private static readonly string[] FailedSignInActions = ["Security.Login.Failed", "Security.TwoFactor.Failed"];

    private sealed record Definition(
        string Name,
        Func<SecurityAlertOptions, SecurityAlertRule> Rule,
        AuditActionFilter Filter,
        AuditGrouping Grouping,
        bool DistinctEntities,
        string Title,
        Func<string, int, string, string> Describe);

    private static readonly Definition[] Definitions =
    [
        new(nameof(SecurityAlertOptions.FailedSignIns), o => o.FailedSignIns,
            new AuditActionFilter(FailedSignInActions), AuditGrouping.None, false,
            "Many failed sign-ins",
            (_, count, window) => $"{count} failed sign-ins (wrong email, password or code) across all accounts in the last {window}."),
        new(nameof(SecurityAlertOptions.FailedSignInAccountsPerIp), o => o.FailedSignInAccountsPerIp,
            new AuditActionFilter(FailedSignInActions), AuditGrouping.ActorIp, true,
            "Sign-in attempts on many accounts from one address",
            (who, count, window) => $"Failed sign-ins on {count} different accounts from {who} in the last {window}."),
        new(nameof(SecurityAlertOptions.Lockouts), o => o.Lockouts,
            new AuditActionFilter(["Security.Account.AutoLocked"]), AuditGrouping.None, false,
            "Several accounts locked",
            (_, count, window) => $"{count} accounts were locked after too many failed attempts in the last {window}."),
        new(nameof(SecurityAlertOptions.CrossIspAttempts), o => o.CrossIspAttempts,
            new AuditActionFilter(["Security.AccessDenied.CrossIsp"]), AuditGrouping.ActorUser, false,
            "Attempts to open other ISPs' records",
            (who, count, window) => $"{who} tried to open records of other ISPs {count} times in the last {window}."),
        new(nameof(SecurityAlertOptions.RecordViews), o => o.RecordViews,
            new AuditActionFilter([], DataAccessViewedSuffix), AuditGrouping.ActorUser, false,
            "Unusually many records opened",
            (who, count, window) => $"{who} opened {count} records in the last {window}."),
        new(nameof(SecurityAlertOptions.Exports), o => o.Exports,
            new AuditActionFilter([], ".Exported"), AuditGrouping.ActorUser, false,
            "Unusually many exports",
            (who, count, window) => $"{who} exported data to Excel {count} times in the last {window}."),
        new(nameof(SecurityAlertOptions.RateLimited), o => o.RateLimited,
            new AuditActionFilter([RateLimitedAction]), AuditGrouping.Entity, false,
            "Repeatedly refused for too many requests",
            (who, count, window) => $"{who} was refused for sending too many requests in {count} different minutes within the last {window}."),
        new(nameof(SecurityAlertOptions.InvalidCrmApiKey), o => o.InvalidCrmApiKey,
            new AuditActionFilter([InvalidApiKeyAction]), AuditGrouping.Entity, false,
            "Calls to the CRM interface with a wrong API key",
            (who, count, window) => $"{who} called the CRM inbound interface with a missing or wrong API key in {count} different minute(s) within the last {window}.")
    ];

    private const string DataAccessViewedSuffix = Audit.DataAccessAuditor.ViewedSuffix;

    private readonly ISecurityAlertStore _store;
    private readonly IClock _clock;
    private readonly IOptionsMonitor<SecurityAlertOptions> _options;
    private readonly IOptionsMonitor<EmailNotificationOptions> _emailOptions;
    private readonly ILogger<SecurityAlertService> _logger;

    public SecurityAlertService(
        ISecurityAlertStore store,
        IClock clock,
        IOptionsMonitor<SecurityAlertOptions> options,
        IOptionsMonitor<EmailNotificationOptions> emailOptions,
        ILogger<SecurityAlertService> logger)
    {
        _store = store;
        _clock = clock;
        _options = options;
        _emailOptions = emailOptions;
        _logger = logger;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var options = _options.CurrentValue;

        if (!options.Enabled)
        {
            return 0;
        }

        var raised = 0;
        IReadOnlyList<AlertRecipient>? administrators = null;

        foreach (var definition in Definitions)
        {
            var rule = definition.Rule(options);

            if (!rule.Enabled)
            {
                continue;
            }

            var now = _clock.UtcNow;
            var counts = await _store.CountAsync(definition.Filter, now - rule.Window, definition.Grouping, definition.DistinctEntities, cancellationToken)
                .ConfigureAwait(false);

            foreach (var count in counts.Where(c => c.Count >= rule.Threshold))
            {
                var subject = Subject(definition.Grouping, count.Key);

                if (subject is null)
                {
                    continue;
                }

                var actionCode = AlertActionPrefix + definition.Name;
                var lastAlert = await _store.LastAlertAtAsync(actionCode, subject, cancellationToken).ConfigureAwait(false);

                if (lastAlert is not null && now - lastAlert.Value < options.Cooldown)
                {
                    continue;
                }

                administrators ??= await _store.AdministratorsAsync(cancellationToken).ConfigureAwait(false);
                var who = await DescribeAsync(subject, cancellationToken).ConfigureAwait(false);
                var window = Describe(rule.Window);
                var description = definition.Describe(who, count.Count, window);
                var detail = JsonSerializer.Serialize(new
                {
                    rule = definition.Name,
                    subject,
                    count = count.Count,
                    threshold = rule.Threshold,
                    windowMinutes = (int)rule.Window.TotalMinutes,
                    since = now - rule.Window,
                    description
                });

                var alert = new SecurityAlertRecord(actionCode, definition.Name, subject, definition.Title, description, detail, now);
                var auditId = await _store.SaveAlertAsync(
                    alert, administrators, id => Emails(options, alert, rule, window, administrators, id), cancellationToken).ConfigureAwait(false);

                _logger.LogWarning(
                    AlertEventId,
                    "Security alert {Rule} for {Subject}: {Description} (count {Count}, threshold {Threshold}, window {Window}; audit entry {AuditId}; notified {Recipients} administrator(s)).",
                    definition.Name, subject, description, count.Count, rule.Threshold, rule.Window, auditId, administrators.Count);

                raised++;
            }
        }

        return raised;
    }

    private static string? Subject(AuditGrouping grouping, string? key) => grouping switch
    {
        AuditGrouping.None => "All",
        AuditGrouping.ActorUser when !string.IsNullOrWhiteSpace(key) => "User:" + key,
        AuditGrouping.ActorIp when !string.IsNullOrWhiteSpace(key) => "Client:" + key,
        AuditGrouping.Entity when !string.IsNullOrWhiteSpace(key) => key,
        _ => null
    };

    private async Task<string> DescribeAsync(string subject, CancellationToken cancellationToken)
    {
        if (subject.StartsWith("User:", StringComparison.Ordinal) &&
            long.TryParse(subject.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
        {
            return await _store.DescribeUserAsync(userId, cancellationToken).ConfigureAwait(false) ?? $"User {userId}";
        }

        return subject.StartsWith("Client:", StringComparison.Ordinal) ? "IP address " + subject[7..] : subject;
    }

    private IReadOnlyCollection<SecurityAlertEmail> Emails(
        SecurityAlertOptions options, SecurityAlertRecord alert, SecurityAlertRule rule, string window,
        IReadOnlyList<AlertRecipient> recipients, long auditId)
    {
        var emailOptions = _emailOptions.CurrentValue;

        if (!emailOptions.Enabled)
        {
            return [];
        }

        var link = string.IsNullOrWhiteSpace(emailOptions.PortalBaseUrl)
            ? null
            : emailOptions.PortalBaseUrl.TrimEnd('/') + AlertPath(auditId);

        return
        [
            .. recipients.Where(r => !string.IsNullOrWhiteSpace(r.Email)).Select(recipient =>
            {
                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["RecipientName"] = recipient.FullName,
                    ["Title"] = alert.Title,
                    ["Description"] = alert.Description,
                    ["Rule"] = alert.Rule,
                    ["Threshold"] = rule.Threshold.ToString(CultureInfo.InvariantCulture),
                    ["Window"] = window,
                    ["DetectedAt"] = alert.DetectedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    ["Link"] = link,
                    ["LinkText"] = "Open the alert"
                };

                var rendered = EmailNotificationRenderer.Render(AlertEntityType, options.Email, values, emailOptions.IsHtml);
                return new SecurityAlertEmail(recipient.Email!, rendered.Subject, rendered.Body);
            })
        ];
    }

    /// <summary>The audit log with the alert's entry open.</summary>
    public static string AlertPath(long auditId) =>
        "/AccessManagement/AuditLog?open=" + auditId.ToString(CultureInfo.InvariantCulture);

    /// <summary>"10 minutes", "1 hour", "1 day", "90 minutes".</summary>
    public static string Describe(TimeSpan window) => window switch
    {
        _ when window.TotalDays >= 1 && window.TotalDays % 1 == 0 => Plural((int)window.TotalDays, "day"),
        _ when window.TotalHours >= 1 && window.TotalHours % 1 == 0 => Plural((int)window.TotalHours, "hour"),
        _ => Plural((int)Math.Round(window.TotalMinutes), "minute")
    };

    private static string Plural(int value, string unit) =>
        value.ToString(CultureInfo.InvariantCulture) + " " + unit + (value == 1 ? string.Empty : "s");
}

/// <summary>Runs <see cref="ISecurityAlertService.RunAsync"/> every <see cref="SecurityAlertOptions.CheckInterval"/>.</summary>
public sealed class SecurityAlertScheduler : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<SecurityAlertOptions> _options;
    private readonly ILogger<SecurityAlertScheduler> _logger;

    public SecurityAlertScheduler(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<SecurityAlertOptions> options,
        ILogger<SecurityAlertScheduler> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ISecurityAlertService>();
                await service.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Security alert check failed; will retry on the next interval.");
            }

            try
            {
                await Task.Delay(_options.CurrentValue.CheckInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
        }
    }
}
