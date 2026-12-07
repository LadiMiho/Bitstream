using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Bitstream.Application.Abstractions.Persistence;
using Bitstream.Application.Services.Security;

namespace Bitstream.Hosting.Security;

/// <summary>
/// Writes the security events that happen outside any service — a request refused for exceeding
/// a rate limit, a CRM call with a wrong API key — to the audit log, where
/// <see cref="SecurityAlertService"/> looks for patterns. At most one entry per event, subject
/// and minute: a flood of refused requests must not turn into a flood of database writes. The
/// subject is the signed-in user (<c>User:{id}</c>) or else the client address (<c>Client:{ip}</c>).
/// </summary>
public static class SecurityEventRecorder
{
    /// <summary>For <c>RateLimiterOptions.OnRejected</c>.</summary>
    public static Task RateLimitedAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        RecordAsync(httpContext, SecurityAlertService.RateLimitedAction, cancellationToken);

    /// <summary>A CRM inbound call with a missing or wrong API key.</summary>
    public static Task InvalidApiKeyAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
        RecordAsync(httpContext, SecurityAlertService.InvalidApiKeyAction, cancellationToken);

    private static async Task RecordAsync(HttpContext httpContext, string actionCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var ip = httpContext.Connection.RemoteIpAddress?.ToString();
        var (entityType, entityId) = !string.IsNullOrEmpty(userId) ? ("User", userId) : ("Client", ip ?? "unknown");
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

        var throttle = httpContext.RequestServices.GetService<SecurityEventThrottle>();
        if (throttle is not null && !throttle.ShouldRecord($"{actionCode}|{entityType}:{entityId}", minute))
        {
            return;
        }

        try
        {
            var auditWriter = httpContext.RequestServices.GetRequiredService<IAuditWriter>();
            var detail = $"{{\"path\":{JsonSerializer.Serialize(httpContext.Request.Path.Value)}," +
                         $"\"ip\":{JsonSerializer.Serialize(ip)}," +
                         $"\"minute\":{minute.ToString(CultureInfo.InvariantCulture)}}}";

            await auditWriter.WriteAsync(actionCode, entityType, entityId, null, detail, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Recording must never turn a refusal into a server error.
            httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(SecurityEventRecorder))
                .LogWarning(exception, "Could not record security event {ActionCode} for {EntityType} {EntityId}.", actionCode, entityType, entityId);
        }
    }
}

/// <summary>
/// Remembers, per host, which event and subject were last recorded in which minute, so
/// <see cref="SecurityEventRecorder"/> writes at most one entry per minute for each. Registered
/// as a singleton by <see cref="AddBitstreamSecurityEventRecording"/>.
/// </summary>
public sealed class SecurityEventThrottle
{
    private const int PruneAbove = 10_000;

    private readonly ConcurrentDictionary<string, long> _lastRecordedMinute = new(StringComparer.Ordinal);

    public bool ShouldRecord(string key, long minute)
    {
        var recorded = false;
        _lastRecordedMinute.AddOrUpdate(
            key,
            _ => { recorded = true; return minute; },
            (_, last) => { recorded = last != minute; return minute; });

        if (recorded && _lastRecordedMinute.Count > PruneAbove)
        {
            foreach (var stale in _lastRecordedMinute.Where(pair => pair.Value < minute).Select(pair => pair.Key).ToList())
            {
                _lastRecordedMinute.TryRemove(stale, out _);
            }
        }

        return recorded;
    }

    /// <summary>Registers the throttle; call from each host that records security events.</summary>
    public static IServiceCollection AddBitstreamSecurityEventRecording(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<SecurityEventThrottle>();
        return services;
    }
}
