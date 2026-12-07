using Bitstream.Application.Services.Notifications;
using Bitstream.Application.Services.Security;
using Bitstream.Domain.Entities;
using Bitstream.Domain.Enums;

namespace Bitstream.Web.Presentation;

/// <summary>
/// How a <see cref="UserNotification"/> reads on screen. Notifications store the status codes,
/// not text, so they are always worded with the current labels.
/// </summary>
public static class NotificationPresenter
{
    public static string Title(UserNotification notification) => notification.EntityType == SecurityAlertService.AlertEntityType
        ? "Security alert"
        : $"{RequestStatusText.RequestType(notification.EntityType)} {notification.EntityPublicId}";

    /// <summary>
    /// "Status changed from A to B", or "New request: B" for a request that was just created. A
    /// security alert reads as its rule; what happened is in the notification's detail.
    /// </summary>
    public static string Message(UserNotification notification) => notification.EntityType == SecurityAlertService.AlertEntityType
        ? StatusLabel(notification.EntityType, notification.Status)
        : notification.PreviousStatus is null
            ? $"New request: {StatusLabel(notification.EntityType, notification.Status)}"
            : $"Status changed from {StatusLabel(notification.EntityType, notification.PreviousStatus)} to {StatusLabel(notification.EntityType, notification.Status)}";

    public static string StatusLabel(string entityType, string status) => entityType == SecurityAlertService.AlertEntityType
        ? SecurityAlertLabel(status)
        : RequestStatusText.For(entityType, status);

    /// <summary>The rule names of <see cref="SecurityAlertOptions"/>, as people read them.</summary>
    public static string SecurityAlertLabel(string rule) => rule switch
    {
        nameof(SecurityAlertOptions.FailedSignIns) => "Many failed sign-ins",
        nameof(SecurityAlertOptions.FailedSignInAccountsPerIp) => "Many accounts tried from one address",
        nameof(SecurityAlertOptions.Lockouts) => "Several accounts locked",
        nameof(SecurityAlertOptions.CrossIspAttempts) => "Attempts on other ISPs' records",
        nameof(SecurityAlertOptions.RecordViews) => "Unusually many records opened",
        nameof(SecurityAlertOptions.Exports) => "Unusually many exports",
        nameof(SecurityAlertOptions.RateLimited) => "Repeatedly refused for too many requests",
        nameof(SecurityAlertOptions.InvalidCrmApiKey) => "Wrong CRM API key",
        _ => rule
    };

    public static string StatusPillClass(string entityType, string status) => entityType switch
    {
        SecurityAlertService.AlertEntityType => "status-pill bg-state-blocked/15 text-state-blocked",
        NotificationEntityTypes.ActivationRequest when Enum.TryParse<ActivationRequestStatus>(status, out var parsed) => ActivationStatusLabels.PillClass(parsed),
        NotificationEntityTypes.PostActivationRequest => PostActivationRequestLabels.PillClass(status),
        _ => "status-pill bg-surface-muted text-ink-muted"
    };

    /// <summary>The screen that shows the request, with its details drawer opened.</summary>
    public static string TargetUrl(UserNotification notification) =>
        notification.EntityType == SecurityAlertService.AlertEntityType && long.TryParse(notification.EntityPublicId, out var auditId)
            ? SecurityAlertService.AlertPath(auditId)
            : RequestStatusText.RequestPath(notification.EntityType, notification.EntityPublicId);

    /// <summary>The link a notification is opened through: it is marked read, then the request is shown.</summary>
    public static string OpenUrl(UserNotification notification) => $"/Notifications/{notification.NotificationId}/Open";
}
