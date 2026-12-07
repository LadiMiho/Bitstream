using System.Text.Json;
using Bitstream.Application.Abstractions.Persistence;

namespace Bitstream.Application.Services.Audit;

/// <summary>
/// Records that someone opened a single record (security requirement: data access is logged).
/// Called by the screens and endpoints that show one record — an activation or post-activation
/// request, a complaint ticket, a user, an ISP, an audit entry — only after the record was found
/// and the caller was allowed to see it; a refused attempt is already logged on its own
/// (<c>Security.AccessDenied.CrossIsp</c>). List searches are not recorded here: they are in the
/// request log, and exports are audited by the service that produces them.
/// </summary>
public interface IDataAccessAuditor
{
    /// <summary>
    /// Writes <c>{entityType}.Viewed</c> for the record, with the same EntityType and EntityId the
    /// record's own audit entries use, so the audit log's filters find views next to changes.
    /// </summary>
    Task RecordViewAsync(string entityType, string entityId, string? publicId = null, CancellationToken cancellationToken = default);
}

public sealed class DataAccessAuditor : IDataAccessAuditor
{
    /// <summary>Suffix of every view entry's action code, e.g. <c>ActivationRequest.Viewed</c>.</summary>
    public const string ViewedSuffix = ".Viewed";

    private readonly IAuditWriter _auditWriter;

    public DataAccessAuditor(IAuditWriter auditWriter) => _auditWriter = auditWriter;

    public Task RecordViewAsync(string entityType, string entityId, string? publicId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);

        var detail = publicId is null ? null : $"{{\"publicId\":{JsonSerializer.Serialize(publicId)}}}";

        return _auditWriter.WriteAsync(entityType + ViewedSuffix, entityType, entityId, null, detail, cancellationToken);
    }
}
