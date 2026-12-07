namespace Bitstream.Application.Abstractions.Persistence;

/// <summary>Which audit entries a security rule counts: these exact action codes, or every code ending in <see cref="Suffix"/>.</summary>
public sealed record AuditActionFilter(IReadOnlyCollection<string> ActionCodes, string? Suffix = null);

/// <summary>What the counted audit entries are grouped by.</summary>
public enum AuditGrouping
{
    /// <summary>One total across everyone.</summary>
    None,

    /// <summary>Per signed-in user (ActorUserId).</summary>
    ActorUser,

    /// <summary>Per client IP address (ActorIp).</summary>
    ActorIp,

    /// <summary>Per recorded subject (EntityType:EntityId), e.g. <c>User:12</c> or <c>Client:10.1.2.3</c>.</summary>
    Entity
}

/// <summary>A group's count; <see cref="Key"/> is null for <see cref="AuditGrouping.None"/>.</summary>
public sealed record AuditCount(string? Key, int Count);

/// <summary>An administrator an alert goes to.</summary>
public sealed record AlertRecipient(long UserId, string? Email, string FullName);

/// <summary>A raised alert, as the store writes it.</summary>
public sealed record SecurityAlertRecord(
    string ActionCode,
    string Rule,
    string Subject,
    string Title,
    string Description,
    string DetailJson,
    DateTimeOffset DetectedAt);

/// <summary>One alert email, rendered, for one administrator.</summary>
public sealed record SecurityAlertEmail(string Recipient, string Subject, string Body);

/// <summary>Reads the audit log for the security rules and writes the alerts they raise.</summary>
public interface ISecurityAlertStore
{
    /// <summary>
    /// Counts the matching audit entries since <paramref name="since"/>, grouped as asked. With
    /// <paramref name="distinctEntities"/> the count per group is of different EntityIds instead
    /// (e.g. different accounts tried from one IP).
    /// </summary>
    Task<IReadOnlyList<AuditCount>> CountAsync(
        AuditActionFilter filter, DateTimeOffset since, AuditGrouping grouping, bool distinctEntities, CancellationToken cancellationToken);

    /// <summary>When the last alert with this action code was raised for this subject, if ever.</summary>
    Task<DateTimeOffset?> LastAlertAtAsync(string actionCode, string subject, CancellationToken cancellationToken);

    /// <summary>The active users with the Administrator role.</summary>
    Task<IReadOnlyList<AlertRecipient>> AdministratorsAsync(CancellationToken cancellationToken);

    /// <summary>"Full Name (email)" of a user, or null when there is no such user.</summary>
    Task<string?> DescribeUserAsync(long userId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the alert to the audit log, then a bell notification for each recipient and the
    /// queued emails (sent by the email dispatcher). Returns the alert's audit entry id.
    /// </summary>
    Task<long> SaveAlertAsync(
        SecurityAlertRecord alert,
        IReadOnlyCollection<AlertRecipient> notify,
        Func<long, IReadOnlyCollection<SecurityAlertEmail>> emailsFor,
        CancellationToken cancellationToken);
}
