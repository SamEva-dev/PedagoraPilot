using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Organizations;

namespace PedagoraPilot.Infrastructure.Persistence.Repositories;
public sealed class OrganizationRepository : Repository<Organization>, IOrganizationRepository
{
    public OrganizationRepository(PedagoraPilotDbContext dbContext) : base(dbContext)
    {
    }

    public Task<Organization?> GetByOwnerUserIdAsync(Guid ownerUserId, bool isTracking = false, CancellationToken cancellationToken = default) => Query(isTracking).Where(x => x.OwnerUserId == ownerUserId).OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
    public async Task LockProvisioningAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var key = "pedagora:organization-provisioning:" + ownerUserId.ToString("D");
        await DbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
    }
    public Task<bool> CodeExistsAsync(string code, CancellationToken cancellationToken = default) => Query(isTracking: false).AnyAsync(x => x.Code.Value == code, cancellationToken);
}
