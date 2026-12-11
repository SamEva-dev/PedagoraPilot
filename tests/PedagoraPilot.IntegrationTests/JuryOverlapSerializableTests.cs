using Microsoft.EntityFrameworkCore;
using Npgsql;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Infrastructure.Persistence;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// Disposable test database only: the collection fixture recreates it.
[Collection(PostgresCollection.Name)]
public sealed class JuryOverlapSerializableTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Two_concurrent_predicate_checks_for_same_jury_cannot_both_commit()
    {
        var organization = Guid.NewGuid();
        var user = Guid.NewGuid();
        var first = CertificationExamSessionId.New();
        var second = CertificationExamSessionId.New();
        var bothRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        async Task<bool> Assign(CertificationExamSessionId session)
        {
            await using var db = fixture.CreateContext();
            var uow = new UnitOfWork(db);
            try
            {
                return await uow.ExecuteInSerializableTransactionAsync(async ct =>
                {
                    // Both candidate sessions are assumed to overlap: test the underlying
                    // read/write predicate conflict independently of handler authorization.
                    Assert.False(await db.JuryAssignments.AsNoTracking().AnyAsync(x =>
                        x.OrganizationId == organization && x.AuthGateUserId == user, ct));
                    if (Interlocked.Increment(ref readers) == 2) bothRead.TrySetResult(true);
                    await bothRead.Task.WaitAsync(ct);
                    db.JuryAssignments.Add(JuryAssignment.Create(organization, session, user, "Examiner", "jury"));
                    await uow.SaveChangesAsync(ct);
                    return true;
                }, timeout.Token);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure) { return false; }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == PostgresErrorCodes.SerializationFailure) { return false; }
        }

        var results = await Task.WhenAll(Assign(first), Assign(second));
        Assert.Single(results, x => x);
        await using var verify = fixture.CreateContext();
        Assert.Equal(1, await verify.JuryAssignments.CountAsync(x => x.OrganizationId == organization && x.AuthGateUserId == user));
    }
}
