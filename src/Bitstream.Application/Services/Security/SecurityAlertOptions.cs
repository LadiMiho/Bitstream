using Bitstream.Application.Services.Notifications;
using Microsoft.Extensions.Options;

namespace Bitstream.Application.Services.Security;

/// <summary>One detection rule: raise an alert when <see cref="Threshold"/> is reached within <see cref="Window"/>.</summary>
public sealed class SecurityAlertRule
{
    public bool Enabled { get; set; } = true;

    public int Threshold { get; set; }

    public TimeSpan Window { get; set; }
}

/// <summary>
/// Security alerting (<c>Security:Alerts</c>): which unusual activity is looked for, how much of it
/// raises an alert, and how the alert reads in its email. Every value can be changed in
/// configuration (appsettings or <c>BITSTREAM_Security__Alerts__...</c> environment variables);
/// the host refuses to start with a value that makes no sense. An alert goes to every active
/// Administrator, in the notification bell and by email (when notification emails are on), is
/// written to the audit log as <c>Security.Alert.{Rule}</c>, and is logged as a warning with event
/// id <see cref="SecurityAlertService.AlertEventId"/> for the log collector or SIEM.
/// </summary>
public sealed class SecurityAlertOptions
{
    public const string SectionName = "Security:Alerts";

    /// <summary>Off: nothing is checked and no alert is raised.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the rules are checked.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>After an alert, the same rule for the same user, IP or client stays quiet this long.</summary>
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Failed sign-ins (wrong email, password or code) across all accounts.</summary>
    public SecurityAlertRule FailedSignIns { get; set; } = new() { Threshold = 20, Window = TimeSpan.FromMinutes(10) };

    /// <summary>Different accounts with a failed sign-in from one IP address (password spraying).</summary>
    public SecurityAlertRule FailedSignInAccountsPerIp { get; set; } = new() { Threshold = 5, Window = TimeSpan.FromMinutes(10) };

    /// <summary>Accounts locked after too many failed attempts, across all accounts.</summary>
    public SecurityAlertRule Lockouts { get; set; } = new() { Threshold = 3, Window = TimeSpan.FromMinutes(10) };

    /// <summary>Attempts by one user to open another ISP's records.</summary>
    public SecurityAlertRule CrossIspAttempts { get; set; } = new() { Threshold = 3, Window = TimeSpan.FromMinutes(10) };

    /// <summary>Single records (requests, tickets, users, ISPs, audit entries) opened by one user.</summary>
    public SecurityAlertRule RecordViews { get; set; } = new() { Threshold = 200, Window = TimeSpan.FromHours(1) };

    /// <summary>Exports to Excel by one user.</summary>
    public SecurityAlertRule Exports { get; set; } = new() { Threshold = 10, Window = TimeSpan.FromDays(1) };

    /// <summary>
    /// Minutes in which one user (or, before sign-in, one IP address) was refused for sending too many
    /// requests (HTTP 429). Refusals are recorded at most once per minute per user or address.
    /// </summary>
    public SecurityAlertRule RateLimited { get; set; } = new() { Threshold = 5, Window = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// Minutes in which one IP address called the CRM inbound API with a missing or wrong API key.
    /// Recorded at most once per minute per address; 1 means any such call raises an alert.
    /// </summary>
    public SecurityAlertRule InvalidCrmApiKey { get; set; } = new() { Threshold = 1, Window = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// The alert email. Placeholders: {RecipientName}, {Title}, {Description}, {Rule}, {Threshold},
    /// {Window}, {DetectedAt}, {Link}. Sent in the format of <c>Notifications:Email:Format</c>.
    /// </summary>
    public EmailTemplate Email { get; set; } = new()
    {
        Subject = "Security alert: {Title}",
        Body = "Hello {RecipientName},\n\nThe Bitstream Portal raised a security alert.\n\n{Description}\n\n" +
               "Rule: {Rule} (alert at {Threshold} within {Window}). Detected at {DetectedAt} UTC.\n\n" +
               "Please review the activity in the audit log."
    };

    public IEnumerable<(string Name, SecurityAlertRule Rule)> Rules()
    {
        yield return (nameof(FailedSignIns), FailedSignIns);
        yield return (nameof(FailedSignInAccountsPerIp), FailedSignInAccountsPerIp);
        yield return (nameof(Lockouts), Lockouts);
        yield return (nameof(CrossIspAttempts), CrossIspAttempts);
        yield return (nameof(RecordViews), RecordViews);
        yield return (nameof(Exports), Exports);
        yield return (nameof(RateLimited), RateLimited);
        yield return (nameof(InvalidCrmApiKey), InvalidCrmApiKey);
    }
}

/// <summary>Checks <see cref="SecurityAlertOptions"/> at start-up.</summary>
public sealed class SecurityAlertOptionsValidator : IValidateOptions<SecurityAlertOptions>
{
    public ValidateOptionsResult Validate(string? name, SecurityAlertOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (options.CheckInterval < TimeSpan.FromSeconds(10) || options.CheckInterval > TimeSpan.FromHours(1))
        {
            failures.Add($"Security:Alerts:CheckInterval must be between 10 seconds and 1 hour. Configured: {options.CheckInterval}.");
        }

        if (options.Cooldown < TimeSpan.Zero || options.Cooldown > TimeSpan.FromDays(7))
        {
            failures.Add($"Security:Alerts:Cooldown must be between 0 and 7 days. Configured: {options.Cooldown}.");
        }

        foreach (var (ruleName, rule) in options.Rules())
        {
            if (rule is null)
            {
                failures.Add($"Security:Alerts:{ruleName} is missing.");
                continue;
            }

            if (rule.Threshold < 1)
            {
                failures.Add($"Security:Alerts:{ruleName}:Threshold must be at least 1. Configured: {rule.Threshold}.");
            }

            if (rule.Window < TimeSpan.FromMinutes(1) || rule.Window > TimeSpan.FromDays(7))
            {
                failures.Add($"Security:Alerts:{ruleName}:Window must be between 1 minute and 7 days. Configured: {rule.Window}.");
            }
        }

        if (string.IsNullOrWhiteSpace(options.Email?.Subject) || string.IsNullOrWhiteSpace(options.Email?.Body))
        {
            failures.Add("Security:Alerts:Email needs both a Subject and a Body.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
