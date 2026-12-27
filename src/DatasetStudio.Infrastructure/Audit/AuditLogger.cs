using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Audit;

public sealed class AuditLogger : IAuditLogger
{
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;

    public AuditLogger(
        IAuditLogRepository auditLogs,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock)
    {
        _auditLogs = auditLogs;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task LogAsync(
        string action,
        string entityType,
        string? entityId = null,
        Guid? projectId = null,
        object? details = null,
        CancellationToken ct = default)
    {
        var userId = _currentUser.UserId;
        var userName = string.IsNullOrWhiteSpace(_currentUser.UserName) ? "anonymous" : _currentUser.UserName!;

        var entry = new AuditLog
        {
            UserId = userId,
            UserName = userName,
            ProjectId = projectId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details, ResearchOptions.JsonOptions),
            IpAddress = _currentUser.IpAddress,
            Timestamp = _clock.UtcNow,
            IsSystem = false,
            CreatedAt = _clock.UtcNow
        };

        await _auditLogs.AddAsync(entry, ct);
        await _uow.SaveChangesAsync(ct);
    }

    public async Task LogAsActorAsync(
        Guid? userId,
        string userName,
        bool isSystem,
        string action,
        string entityType,
        string? entityId = null,
        Guid? projectId = null,
        object? details = null,
        CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var entry = new AuditLog
        {
            UserId = userId,
            UserName = string.IsNullOrWhiteSpace(userName) ? "system" : userName,
            ProjectId = projectId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details, ResearchOptions.JsonOptions),
            IpAddress = null,
            Timestamp = now,
            IsSystem = isSystem,
            CreatedAt = now
        };

        await _auditLogs.AddAsync(entry, ct);
        await _uow.SaveChangesAsync(ct);
    }
}
