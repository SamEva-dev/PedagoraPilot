using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Infrastructure.Persistence;

namespace PedagoraPilot.Infrastructure.Reporting;

// Maintenance only; no route or ordinary repository deletion operation is exposed.
public sealed class AuditRetentionRepository(PedagoraPilotDbContext db)
{
    public Task<long> CountAsync(Guid organization, DateTimeOffset cutoff, CancellationToken ct) =>
        db.AuditEntries.AsNoTracking().LongCountAsync(x => x.OrganizationId == organization && x.OccurredAtUtc < cutoff, ct);

    public Task<int> PurgeBatchAsync(Guid organization, DateTimeOffset cutoff, CancellationToken ct)
    {
        if (organization == Guid.Empty || cutoff >= DateTimeOffset.UtcNow)
            throw new ArgumentException("A specific organization and past cutoff are required.");
        // Bounded atomic SQL statement. Concurrent workers skip rows held by another transaction.
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT "Id" FROM audit.audit_entries
                WHERE "OrganizationId" = {organization} AND "OccurredAtUtc" < {cutoff}
                ORDER BY "OccurredAtUtc", "Id" LIMIT 500 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM audit.audit_entries a USING expired e
            WHERE a."Id" = e."Id" AND a."OrganizationId" = {organization} AND a."OccurredAtUtc" < {cutoff}
            """, ct);
    }
}
