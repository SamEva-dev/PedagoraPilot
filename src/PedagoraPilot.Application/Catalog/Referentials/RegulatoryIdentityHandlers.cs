using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;

namespace PedagoraPilot.Application.Catalog.Referentials;

public sealed record RegulatoryIdentityData(string? Registry, string? QualificationLevel, string? Certifier, string? NsfCode,
    string? Formacode, string? PreviousCertificationCode, string? OfficialSource, DateOnly? RegulatoryFrom, DateOnly? RegulatoryTo);
public sealed record RegulatoryIdentityResult(Guid VersionId, long Revision, string? CertificationCode, RegulatoryIdentityData Identity);
public sealed record GetRegulatoryIdentityQuery(Guid VersionId) : IQuery<RegulatoryIdentityResult>;
public sealed record SaveRegulatoryIdentityCommand(Guid VersionId, long ExpectedRevision, RegulatoryIdentityData Identity) : ICommand<RegulatoryIdentityResult>;

internal static class RegulatoryIdentityAccess
{
    internal static RegulatoryIdentityResult Project(ReferentialVersion v) => new(v.Id, v.Version, v.CertificationCode,
        new(v.Registry, v.QualificationLevel, v.Certifier, v.NsfCode, v.Formacode, v.PreviousCertificationCode, v.OfficialSource, v.RegulatoryFrom, v.RegulatoryTo));
    internal static async Task<ReferentialVersion> Load(Guid id, bool manage, ICurrentUser current,
        IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings,
        ITrainingSiteRepository sites, ITrainingProgramRepository programs, CancellationToken ct)
    {
        await TenantCatalogAccess.EnsureReferentialVersionAsync(current, id, versions, refs, offerings, sites, programs, ct, manage);
        var version = await versions.GetByIdAsync(id, manage, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        var reference = await refs.GetByIdAsync(version.ReferentialId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        var program = await programs.GetByIdAsync(reference.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        if (program.OrganizationId.HasValue) TenantScope.Ensure(current, program.OrganizationId.Value);
        // A metadata edit affects the entire version, not just one offering.
        if (manage && current.HasContextualScopeRestrictions) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (manage && !program.OrganizationId.HasValue) TenantScope.RequirePlatform(current);
        return version;
    }
}
public sealed class GetRegulatoryIdentityQueryHandler(ICurrentUser current, IReferentialVersionRepository versions,
    IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs)
    : IRequestHandler<GetRegulatoryIdentityQuery, RegulatoryIdentityResult>
{
    public async Task<RegulatoryIdentityResult> Handle(GetRegulatoryIdentityQuery r, CancellationToken ct) =>
        RegulatoryIdentityAccess.Project(await RegulatoryIdentityAccess.Load(r.VersionId, false, current, versions, refs, offerings, sites, programs, ct));
}
public sealed class SaveRegulatoryIdentityCommandHandler(ICurrentUser current, IReferentialVersionRepository versions,
    IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs)
    : IRequestHandler<SaveRegulatoryIdentityCommand, RegulatoryIdentityResult>
{
    public async Task<RegulatoryIdentityResult> Handle(SaveRegulatoryIdentityCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var i = r.Identity ?? throw new ConflictApplicationException("REFERENTIAL_REGULATORY_LENGTH_INVALID");
        v.SetRegulatoryIdentity(i.Registry, i.QualificationLevel, i.Certifier, i.NsfCode, i.Formacode, i.PreviousCertificationCode, i.OfficialSource, i.RegulatoryFrom, i.RegulatoryTo);
        return RegulatoryIdentityAccess.Project(v);
    }
}
