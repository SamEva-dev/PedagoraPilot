using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Infrastructure.Persistence;

namespace PedagoraPilot.Infrastructure.Access;

/// <summary>Reconciles historical Student projections without creating enrollments.</summary>
public sealed class StudentMemberProjectionBackfillService(
    IServiceScopeFactory scopeFactory,
    ILogger<StudentMemberProjectionBackfillService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scanScope = scopeFactory.CreateAsyncScope();
            var scan = scanScope.ServiceProvider.GetRequiredService<PedagoraPilotDbContext>();
            var ids = await scan.OrganizationMembers.AsNoTracking()
                .Where(x => x.IsActive && scan.StudentProfiles.Any(p => p.MemberId == x.Id && p.IsActive))
                .Select(x => x.Id).ToListAsync(stoppingToken);

            foreach (var id in ids)
            {
                stoppingToken.ThrowIfCancellationRequested();
                try
                {
                    // A fresh scope and transaction prevent a failed identity from poisoning the next one.
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<PedagoraPilotDbContext>();
                    var provisioner = scope.ServiceProvider.GetRequiredService<IStudentMemberProvisioner>();
                    var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                    var persons = scope.ServiceProvider.GetRequiredService<IPersonRepository>();
                    var learners = scope.ServiceProvider.GetRequiredService<ILearnerProfileRepository>();
                    await unitOfWork.ExecuteInSerializableTransactionAsync(async ct =>
                    {
                        var student = await db.OrganizationMembers.AsNoTracking().SingleOrDefaultAsync(x =>
                            x.Id == id && x.IsActive && x.AuthGateUserId != Guid.Empty &&
                            (x.AccessLifecycleState == null || x.AccessLifecycleState == "Active") &&
                            x.PendingRoleChangeTo == null && x.PendingRoleChangeFrom == null &&
                            db.StudentProfiles.Any(p => p.MemberId == x.Id && p.IsActive), ct);
                        if (student is null) return false;
                        var person = await persons.GetByEmailAsync(student.Email, false, ct);
                        if (person is not null)
                        {
                            var learner = await learners.GetByPersonIdAsync(person.Id, false, ct);
                            // Do not overwrite an existing valid learner's contact data on every startup.
                            if (learner?.AuthGateUserId == student.AuthGateUserId) return false;
                        }
                        await provisioner.EnsureAsync(student.OrganizationId, student.AuthGateUserId, student.Email,
                            student.FirstName, student.LastName, null, ct: ct);
                        await unitOfWork.SaveChangesAsync(ct);
                        return true;
                    }, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogError("Student projection reconciliation failed for member {MemberId} ({ErrorType}).", id, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError("Unable to scan Student projections at startup ({ErrorType}).", ex.GetType().Name);
        }
    }
}
