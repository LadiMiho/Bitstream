using System.Globalization;
using Bitstream.Application.Abstractions.Persistence;
using Bitstream.Application.Abstractions.Time;
using Bitstream.Application.Services.Security;
using Bitstream.Domain.Entities;
using Bitstream.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Bitstream.Infrastructure.Persistence.Repositories;

/// <summary>
/// <see cref="ISecurityAlertStore"/> over <c>sec.AuditLog</c>: the counts behind the security
/// rules (served by the timestamp index, IX_AuditLog_Timestamp), and the alert itself as an audit
/// entry, bell notifications (<c>portal.UserNotification</c>) and queued emails (<c>ops.Notification</c>).
/// </summary>
public sealed class SecurityAlertStore : ISecurityAlertStore
{
    private const int MaxDetailLength = 1000;
    private const string AdministratorRoleName = "Administrator";

    private readonly BitstreamDbContext _dbContext;
    private readonly ICurrentUserContext _currentUser;
    private readonly IClock _clock;

    public SecurityAlertStore(BitstreamDbContext dbContext, ICurrentUserContext currentUser, IClock clock)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<IReadOnlyList<AuditCount>> CountAsync(
        AuditActionFilter filter, DateTimeOffset since, AuditGrouping grouping, bool distinctEntities, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var entries = _dbContext.AuditLog.AsNoTracking().Where(a => a.Timestamp >= since);
        var codes = filter.ActionCodes.ToList();
        var suffix = filter.Suffix;

        entries = suffix is null
            ? entries.Where(a => codes.Contains(a.ActionCode))
            : entries.Where(a => codes.Contains(a.ActionCode) || a.ActionCode.EndsWith(suffix));

        // Grouped in the database to (key, entity) pairs, then counted here: a distinct count per
        // group translates differently per provider, and the pairs within one window are few.
        var keyed = grouping switch
        {
            AuditGrouping.None => entries.Select(a => new { Key = (string?)null, a.EntityId }),
            AuditGrouping.ActorUser => entries.Where(a => a.ActorUserId != null)
                .Select(a => new { Key = (string?)a.ActorUserId!.Value.ToString(), a.EntityId }),
            AuditGrouping.ActorIp => entries.Where(a => a.ActorIp != null).Select(a => new { Key = (string?)a.ActorIp, a.EntityId }),
            _ => entries.Where(a => a.EntityId != null).Select(a => new { Key = (string?)(a.EntityType + ":" + a.EntityId), a.EntityId })
        };

        if (distinctEntities)
        {
            var pairs = await keyed.Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            return [.. pairs.GroupBy(p => p.Key).Select(g => new AuditCount(g.Key, g.Count(p => p.EntityId != null)))];
        }

        var counts = await keyed.GroupBy(p => p.Key).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. counts.Select(c => new AuditCount(c.Key, c.Count))];
    }

    public async Task<DateTimeOffset?> LastAlertAtAsync(string actionCode, string subject, CancellationToken cancellationToken) =>
        await _dbContext.AuditLog.AsNoTracking()
            .Where(a => a.ActionCode == actionCode && a.EntityType == SecurityAlertService.AlertEntityType && a.EntityId == subject)
            .OrderByDescending(a => a.Timestamp)
            .Select(a => (DateTimeOffset?)a.Timestamp)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Active and not locked: a locked administrator cannot act on an alert.</summary>
    public async Task<IReadOnlyList<AlertRecipient>> AdministratorsAsync(CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;

        return await _dbContext.Users.AsNoTracking()
            .Where(user => user.Status == UserStatus.Active && user.Role.Name == AdministratorRoleName)
            .Where(user => user.LockoutEnd == null || user.LockoutEnd <= now)
            .OrderBy(user => user.Id)
            .Select(user => new AlertRecipient(user.Id, user.Email, user.FullName))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string?> DescribeUserAsync(long userId, CancellationToken cancellationToken) =>
        await _dbContext.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.FullName + " (" + user.Email + ")")
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<long> SaveAlertAsync(
        SecurityAlertRecord alert,
        IReadOnlyCollection<AlertRecipient> notify,
        Func<long, IReadOnlyCollection<SecurityAlertEmail>> emailsFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentNullException.ThrowIfNull(emailsFor);

        var entry = new AuditLog
        {
            Timestamp = alert.DetectedAt,
            ActorUserId = null,
            ActorIp = null,
            ActionCode = alert.ActionCode,
            EntityType = SecurityAlertService.AlertEntityType,
            EntityId = alert.Subject.Length > 64 ? alert.Subject[..64] : alert.Subject,
            OldValue = null,
            NewValue = alert.DetailJson,
            CorrelationId = _currentUser.CorrelationId
        };

        _dbContext.AuditLog.Add(entry);
        await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var auditId = entry.AuditId.ToString(CultureInfo.InvariantCulture);
        var detail = alert.Description.Length > MaxDetailLength ? alert.Description[..MaxDetailLength] : alert.Description;
        var now = _clock.UtcNow;

        foreach (var recipient in notify)
        {
            _dbContext.UserNotifications.Add(new UserNotification
            {
                UserId = recipient.UserId,
                EntityType = SecurityAlertService.AlertEntityType,
                EntityPublicId = auditId,
                Status = alert.Rule,
                Detail = detail,
                CreatedAt = now
            });
        }

        foreach (var email in emailsFor(entry.AuditId))
        {
            _dbContext.Notifications.Add(new Notification
            {
                TemplateCode = SecurityAlertService.AlertEntityType,
                Recipients = email.Recipient,
                Subject = email.Subject.Length > 500 ? email.Subject[..500] : email.Subject,
                BodyRendered = email.Body,
                RelatedEntityType = SecurityAlertService.AlertEntityType,
                RelatedEntityId = entry.AuditId,
                RelatedEntityPublicId = null,
                CreatedAt = now,
                CorrelationId = _currentUser.CorrelationId
            });
        }

        await _dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entry.AuditId;
    }
}
