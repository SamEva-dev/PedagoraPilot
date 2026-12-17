using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Workplace;

namespace PedagoraPilot.Application.Abstractions.Persistence;
public interface IWorkplacePeriodRepository : IRepository<WorkplacePeriod, WorkplacePeriodId>
{
    Task LockAgreementAsync(Guid organizationId, WorkplacePeriodId periodId, CancellationToken cancellationToken);
    Task<bool> OverlapsAsync(EnrollmentId enrollmentId, DateOnly startDate, DateOnly endDate, WorkplacePeriodId? exceptId = null, CancellationToken cancellationToken = default);
}

public interface IWorkplaceActivityDefinitionRepository : IRepository<WorkplaceActivityDefinition, WorkplaceActivityDefinitionId>
{
}

public interface IWorkplaceDocumentRequirementRepository : IRepository<WorkplaceDocumentRequirement, WorkplaceDocumentRequirementId>
{
}
