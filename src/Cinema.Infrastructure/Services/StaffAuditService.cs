using System.Text.Json;
using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Entities;

namespace Cinema.Infrastructure.Services;

public sealed class StaffAuditService(IApplicationDbContext context) : IStaffAuditService
{
    public async Task RecordAsync(
        Guid actorUserId,
        string action,
        string targetEntityType,
        string targetEntityId,
        object? details = null,
        CancellationToken ct = default)
    {
        var json = details is null ? null : JsonSerializer.Serialize(details);
        context.StaffAuditLogs.Add(StaffAuditLog.Create(actorUserId, action, targetEntityType, targetEntityId, json));
        await context.SaveChangesAsync(ct);
    }
}
