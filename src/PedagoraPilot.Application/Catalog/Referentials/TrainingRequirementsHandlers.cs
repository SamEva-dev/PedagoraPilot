using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
namespace PedagoraPilot.Application.Catalog.Referentials;
public sealed record TrainingRequirementsResult(Guid VersionId, long Revision, int TotalHours, ReferentialTrainingRequirements Requirements);
public sealed record GetTrainingRequirementsQuery(Guid VersionId) : IQuery<TrainingRequirementsResult>;
public sealed record SaveTrainingRequirementsCommand(Guid VersionId, long ExpectedRevision, ReferentialTrainingRequirements Requirements) : ICommand<TrainingRequirementsResult>;
internal static class TrainingRequirementsAccess
{
    internal static TrainingRequirementsResult Project(ReferentialVersion v) => new(v.Id, v.Version, v.TotalHours, v.GetTrainingRequirements());
    internal static async Task EnsureGeneric(TrainingProgram p, IProgramFamilyRepository families, CancellationToken ct)
    {
        var dea = await families.GetByCodeAsync("EMERGENCY_MEDICAL", false, ct);
        if (dea is not null && p.FamilyId == dea.Id) throw new ConflictApplicationException("REFERENTIAL_REQUIREMENTS_USE_DEA");
    }
}
public sealed class GetTrainingRequirementsQueryHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs, IProgramFamilyRepository families) : IRequestHandler<GetTrainingRequirementsQuery, TrainingRequirementsResult>
{
    public async Task<TrainingRequirementsResult> Handle(GetTrainingRequirementsQuery r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, false, current, versions, refs, offerings, sites, programs, ct);
        await TrainingRequirementsAccess.EnsureGeneric(await ReferentialModulesAccess.Program(v, refs, programs, ct), families, ct);
        return TrainingRequirementsAccess.Project(v);
    }
}
public sealed class SaveTrainingRequirementsCommandHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs, IProgramFamilyRepository families) : IRequestHandler<SaveTrainingRequirementsCommand, TrainingRequirementsResult>
{
    public async Task<TrainingRequirementsResult> Handle(SaveTrainingRequirementsCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var p = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        await TrainingRequirementsAccess.EnsureGeneric(p, families, ct);
        v.SetTrainingRequirements(r.Requirements, p.OrganizationId);
        return TrainingRequirementsAccess.Project(v);
    }
}
