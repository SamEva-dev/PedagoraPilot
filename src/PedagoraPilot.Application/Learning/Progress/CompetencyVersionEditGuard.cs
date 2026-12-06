using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;

namespace PedagoraPilot.Application.Learning.Progress;

internal static class CompetencyVersionEditGuard
{
    public static async Task<ReferentialVersion> GetDraftAsync(
        ICurrentUser current, Guid versionId, IReferentialVersionRepository versions,
        IReferentialRepository referentials, IProgramOfferingRepository offerings,
        ITrainingSiteRepository sites, ITrainingProgramRepository programs, CancellationToken ct)
    {
        await TenantCatalogAccess.EnsureReferentialVersionAsync(current, versionId, versions,
            referentials, offerings, sites, programs, ct, manage: true);
        // Tracking is intentional for writes: the existing concurrency token protects
        // the status and the competency hierarchy against concurrent mutations.
        var version = await versions.GetByIdAsync(versionId, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        var referential = await referentials.GetByIdAsync(version.ReferentialId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        var program = await programs.GetByIdAsync(referential.ProgramId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        // Match the existing version creation/publication ownership rules. A shared
        // catalogue can be read through an offering, but only the platform may edit it.
        if (program.OrganizationId.HasValue)
            TenantScope.Ensure(current, program.OrganizationId.Value);
        else
            TenantScope.RequirePlatform(current);
        if (version.Status != ReferentialVersionStatus.Draft)
            throw new ConflictApplicationException(ErrorKeys.ReferentialCompetenciesReadOnly);
        return version;
    }
}
