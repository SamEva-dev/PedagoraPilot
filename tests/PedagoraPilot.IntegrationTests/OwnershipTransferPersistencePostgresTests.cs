using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// Existing project fixture recreates its test database. Run ONLY against a disposable test DB.
[Collection(PostgresCollection.Name)]
public sealed class OwnershipTransferPersistencePostgresTests(PostgresFixture fixture)
{
    private static OwnershipTransferIntent Reserve(Organization org, Guid target) =>
        OwnershipTransferIntent.Reserve(OwnershipTransferId.New(), "pedagora-pilot", org.Id, org.OwnerUserId,
            target, "owner", "member", "direction");
    private static OwnershipTransferReceipt Receipt(OwnershipTransferIntent intent) =>
        new(intent.Id.Value, intent.AppId, intent.OrganizationId, intent.ActorId, intent.TargetId,
            intent.PreviousOwnerRole, intent.ExpectedOwnerRole, DateTimeOffset.UtcNow, "IamCommitted");
    private static async Task<Organization> CreateOrganization(PedagoraPilotDbContext db)
    {
        var org = Organization.Provision(Guid.NewGuid(), $"OT-{Guid.NewGuid():N}"[..20], "Ownership persistence test", "FR", "test@example.invalid", null);
        db.Organizations.Add(org);
        await db.SaveChangesAsync();
        return org;
    }

    [Fact]
    public async Task Intent_survives_new_context_and_tenant_read_isolated()
    {
        await using var db = fixture.CreateContext();
        var org = await CreateOrganization(db);
        var intent = Reserve(org, Guid.NewGuid());
        var repository = new OwnershipTransferIntentRepository(db);
        await repository.AddAsync(intent);
        await db.SaveChangesAsync();
        await using var reopened = fixture.CreateContext();
        var reader = new OwnershipTransferIntentRepository(reopened);
        var loaded = await reader.GetAsync(org.Id, intent.Id);
        Assert.NotNull(loaded);
        Assert.Equal(intent.TargetId, loaded.TargetId);
        Assert.Empty(reopened.ChangeTracker.Entries<OwnershipTransferIntent>());
        Assert.Null(await reader.GetAsync(Guid.NewGuid(), intent.Id));
        Assert.Equal(intent.Id, (await reader.GetActiveAsync(org.Id))!.Id);
        Assert.True(await reader.IsTargetReservedAsync(intent.TargetId));
    }

    [Fact]
    public async Task Organization_cannot_hold_two_active_intents_even_after_IAM_commit()
    {
        await using var db = fixture.CreateContext();
        var org = await CreateOrganization(db);
        var first = Reserve(org, Guid.NewGuid());
        db.OwnershipTransferIntents.Add(first);
        await db.SaveChangesAsync();
        first.RecordIamCommit(Receipt(first));
        await db.SaveChangesAsync();
        await using var other = fixture.CreateContext();
        other.OwnershipTransferIntents.Add(Reserve(org, Guid.NewGuid()));
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(first.Id, (await new OwnershipTransferIntentRepository(db).GetActiveAsync(org.Id))!.Id);
    }

    [Fact]
    public async Task Same_candidate_cannot_be_reserved_in_two_organizations()
    {
        await using var db = fixture.CreateContext();
        var orgA = await CreateOrganization(db);
        var orgB = await CreateOrganization(db);
        var target = Guid.NewGuid();
        db.OwnershipTransferIntents.Add(Reserve(orgA, target));
        await db.SaveChangesAsync();
        await using var other = fixture.CreateContext();
        other.OwnershipTransferIntents.Add(Reserve(orgB, target));
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
    }

    [Fact]
    public async Task Stale_tracked_copy_cannot_replace_committed_receipt()
    {
        await using var db = fixture.CreateContext();
        var org = await CreateOrganization(db);
        var intent = Reserve(org, Guid.NewGuid());
        db.OwnershipTransferIntents.Add(intent);
        await db.SaveChangesAsync();
        await using var other = fixture.CreateContext();
        var stale = (await new OwnershipTransferIntentRepository(other).GetAsync(org.Id, intent.Id, isTracking: true))!;
        var receipt = Receipt(intent);
        intent.RecordIamCommit(receipt);
        await db.SaveChangesAsync();
        stale.RecordIamCommit(receipt with { CommittedAtUtc = receipt.CommittedAtUtc.AddSeconds(1) });
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => other.SaveChangesAsync());
        await using var check = fixture.CreateContext();
        var current = (await new OwnershipTransferIntentRepository(check).GetAsync(org.Id, intent.Id))!;
        Assert.Equal(OwnershipTransferState.IamCommitted, current.State);
        // PostgreSQL timestamps have microsecond precision, so compare a truncated tick value.
        Assert.Equal(receipt.CommittedAtUtc.Ticks / 10, current.IamCommittedAtUtc!.Value.Ticks / 10);
    }
}
