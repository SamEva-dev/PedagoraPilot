using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// The existing fixture deletes and recreates its database. Disposable test DB only.
[Collection(PostgresCollection.Name)]
public sealed class OwnershipTransferTransactionIsolationTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Ownership_transaction_uses_serializable_isolation()
    {
        await using var db = fixture.CreateContext();
        var uow = new UnitOfWork(db);
        var result = await uow.ExecuteInSerializableTransactionAsync(ct =>
        {
            Assert.Equal(IsolationLevel.Serializable, db.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel);
            return Task.FromResult(true);
        });
        Assert.True(result);
        Assert.Null(db.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Ownership_transaction_refuses_ambient_read_committed_transaction()
    {
        await using var db = fixture.CreateContext();
        await using var ambient = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var uow = new UnitOfWork(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInSerializableTransactionAsync(_ => Task.FromResult(true)));
    }

    [Fact]
    public async Task Failed_ownership_transaction_rolls_back_even_after_flush()
    {
        await using var db = fixture.CreateContext();
        var org = Organization.Provision(Guid.NewGuid(), $"OT-{Guid.NewGuid():N}"[..20], "Ownership transaction test", "FR", "test@example.invalid", null);
        var uow = new UnitOfWork(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteInSerializableTransactionAsync<bool>(async ct =>
        {
            db.Organizations.Add(org);
            await uow.SaveChangesAsync(ct);
            throw new InvalidOperationException("Simulated interruption after flush");
        }));
        await using var reopened = fixture.CreateContext();
        Assert.False(await reopened.Organizations.AsNoTracking().AnyAsync(x => x.Id == org.Id));
    }
}
