using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Infrastructure.Reporting;
using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Contracts.Reporting;
using PedagoraPilot.Domain.Audit;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;
[Collection(PostgresCollection.Name)]
public sealed class AuditJournalQueryTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Filters_are_applied_before_pagination_and_never_cross_tenants()
    {
        await using var db = fixture.CreateContext();
        string Code() => Guid.NewGuid().ToString("N")[..12];
        var user = Guid.NewGuid();
        var org = Organization.Provision(user, Code(), "Audit A", "FR", "qa@example.test", null);
        var other = Organization.Provision(user, Code(), "Audit B", "FR", "qa@example.test", null);
        db.Organizations.AddRange(org, other);
        db.OrganizationMembers.Add(OrganizationMember.Create(org.Id, user, "audit@example.test", "Alice", "Martin"));
        var entity = Guid.NewGuid().ToString();
        var delta = new AuditDelta([new(Guid.NewGuid(), "attendance.status", "Absent", "Present")], null);
        AuditEntry Entry(Guid tenant, string action, string? name, string label, AuditDelta? change = null) =>
            AuditEntry.Create(tenant, user, name, action, "Test", entity, null, null, null, null,
                AuditChangeCapture.Encode(change, true), AuditChangeCapture.Encode(change, false),
                AuditBusinessEvent.Encode(label, [], change));
        db.AuditEntries.AddRange(Entry(org.Id, "SaveAttendanceCommand", null, "Présence 100%", delta),
            Entry(org.Id, "CreateCohortCommand", "Alice Martin", "Promotion", null),
            Entry(other.Id, "SaveAttendanceCommand", "Alice Martin", "Présence 100%", delta));
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var repo = new ReportingReadRepository(db);
        Task<PagedAuditDto> Get(AuditFilterDto f, int page = 1) => repo.GetAuditAsync(org.Id, null, null, null, null, null, page, 1, filter: f);
        var result = await Get(new(Search: "martin"));
        Assert.Equal(2L, result.Total); Assert.Single(result.Items);
        Assert.NotEqual(result.Items.Single().Id, (await Get(new(Search: "martin"), 2)).Items.Single().Id);
        var changes = await Get(new(Search: "100%", Category: "attendance", EntityId: entity, ChangesOnly: true));
        Assert.Equal(1L, changes.Total); Assert.Single(changes.Items.Single().Changes);
        Assert.Equal(org.Id, changes.Items.Single().OrganizationId);
        Assert.Equal(0L, (await Get(new(Search: "100_"))).Total);
        var export = await repo.GetAuditAsync(org.Id, null, null, null, null, null, 1, 100, filter: new AuditFilterDto(Search: "martin") { ExportSnapshot = true });
        Assert.Equal(2L, export.Total); Assert.Equal("Audit A", export.OrganizationName); Assert.Equal(2, export.Items.Count); Assert.All(export.Items, x => Assert.Equal(org.Id, x.OrganizationId));
        var tooMany = await repo.GetAuditAsync(org.Id, null, null, null, null, null, 1, 1, filter: new AuditFilterDto { ExportSnapshot = true });
        Assert.Equal(2L, tooMany.Total); Assert.Empty(tooMany.Items);
        Assert.Empty(db.ChangeTracker.Entries());
    }
    [Fact]
    public async Task Retention_batch_never_deletes_recent_entries_or_another_tenant()
    {
        await using var db = fixture.CreateContext();
        var user = Guid.NewGuid();
        string Code() => Guid.NewGuid().ToString("N")[..12];
        var org = Organization.Provision(user, Code(), "Retention A", "FR", "qa@example.test", null);
        var other = Organization.Provision(user, Code(), "Retention B", "FR", "qa@example.test", null);
        db.Organizations.AddRange(org, other);
        AuditEntry Entry(Guid? tenant, string action) => AuditEntry.Create(tenant,user,"QA",action,"Test",null,null,null,null,null);
        var expired = Entry(org.Id,"Expired"); var recent = Entry(org.Id,"Recent");
        var foreign = Entry(other.Id,"Expired"); var platform = Entry(null,"Expired");
        db.AuditEntries.AddRange(expired,recent,foreign,platform);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        var expiredIds = new[]{expired.Id.Value,foreign.Id.Value,platform.Id.Value};
        foreach(var id in expiredIds)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE audit.audit_entries SET \"OccurredAtUtc\" = {old} WHERE \"Id\" = {id}");
        var repo = new AuditRetentionRepository(db);
        Assert.Equal(1L, await repo.CountAsync(org.Id,cutoff,default));
        Assert.Equal(1L, await repo.CountAsync(org.Id,cutoff,default)); // preview is non-destructive
        Assert.Equal(1, await repo.PurgeBatchAsync(org.Id,cutoff,default));
        Assert.False(await db.AuditEntries.AsNoTracking().AnyAsync(x=>x.Id==expired.Id));
        Assert.True(await db.AuditEntries.AsNoTracking().AnyAsync(x=>x.Id==recent.Id));
        Assert.True(await db.AuditEntries.AsNoTracking().AnyAsync(x=>x.Id==foreign.Id));
        Assert.True(await db.AuditEntries.AsNoTracking().AnyAsync(x=>x.Id==platform.Id));
    }
}
