using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
namespace PedagoraPilot.Application.Catalog.Referentials;
public sealed record ReferentialModulesResult(Guid VersionId, long Revision, IReadOnlyCollection<string> EnabledModules, IReadOnlyCollection<string> ProgramModules);
public sealed record GetReferentialModulesQuery(Guid VersionId) : IQuery<ReferentialModulesResult>;
public sealed record SaveReferentialModulesCommand(Guid VersionId, long ExpectedRevision, IReadOnlyCollection<string> EnabledModules) : ICommand<ReferentialModulesResult>;
internal static class ReferentialModulesAccess
{
    internal static async Task<TrainingProgram> Program(ReferentialVersion v, IReferentialRepository refs, ITrainingProgramRepository programs, CancellationToken ct)
    {
        var reference = await refs.GetByIdAsync(v.ReferentialId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        return await programs.GetByIdAsync(reference.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
    }
}
public sealed class GetReferentialModulesQueryHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs) : IRequestHandler<GetReferentialModulesQuery, ReferentialModulesResult>
{
    public async Task<ReferentialModulesResult> Handle(GetReferentialModulesQuery r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, false, current, versions, refs, offerings, sites, programs, ct);
        var p = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        var caps = await versions.GetCapabilitiesAsync(new[] { v.Id }, ct);
        return new(v.Id, v.Version, caps.GetValueOrDefault(v.Id, Array.Empty<string>()), p.Capabilities);
    }
}
public sealed class SaveReferentialModulesCommandHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs) : IRequestHandler<SaveReferentialModulesCommand, ReferentialModulesResult>
{
    public async Task<ReferentialModulesResult> Handle(SaveReferentialModulesCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var p = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        var allowed = p.Capabilities.ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);
        if (r.EnabledModules is null || r.EnabledModules.Count == 0 || r.EnabledModules.Any(x => string.IsNullOrWhiteSpace(x) || !allowed.ContainsKey(x.Trim())))
            throw new ConflictApplicationException("REFERENTIAL_MODULES_INVALID");
        v.SetDraftCapabilities(r.EnabledModules.Select(x => allowed[x.Trim()]), p.OrganizationId);
        return new(v.Id, v.Version, v.Capabilities, p.Capabilities);
    }
}
