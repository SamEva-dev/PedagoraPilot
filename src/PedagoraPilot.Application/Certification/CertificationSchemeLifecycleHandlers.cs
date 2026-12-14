using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Application.Certification;

internal static class SchemeLifecycleAccess
{
    internal static async Task<(CertificationScheme Scheme, ReferentialVersion Version, Guid? OrganizationId)> LoadAsync(
        CertificationSchemeId id, long expectedVersion, ICertificationSchemeRepository schemes,
        IReferentialVersionRepository versions, IReferentialRepository referentials,
        IProgramOfferingRepository offerings, ITrainingSiteRepository sites,
        ITrainingProgramRepository programs, ICurrentUser current, CancellationToken ct)
    {
        var scheme = await schemes.Query(true).Include(x => x.Units).Include(x => x.Steps)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CertificationSchemeNotFound);
        await TenantCatalogAccess.EnsureReferentialVersionAsync(current, scheme.ReferentialVersionId,
            versions, referentials, offerings, sites, programs, ct, manage: true);
        var version = await versions.GetByIdAsync(scheme.ReferentialVersionId, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        // Destructive lifecycle operations on a shared catalogue must not affect other tenants.
        var referential = await referentials.GetByIdAsync(version.ReferentialId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        var program = await programs.GetByIdAsync(referential.ProgramId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        if (program.OrganizationId.HasValue) TenantScope.Ensure(current, program.OrganizationId.Value);
        else TenantScope.RequirePlatform(current);
        if (scheme.Version != expectedVersion || expectedVersion <= 0)
            throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        return (scheme, version, program.OrganizationId);
    }

    internal static async Task EnsureUniqueAsync(ICertificationSchemeRepository schemes, Guid versionId,
        string? code, CertificationSchemeId? except, CancellationToken ct)
    {
        var normalized = (code ?? string.Empty).Trim().ToUpperInvariant();
        var query = schemes.Query(false).Where(x => x.ReferentialVersionId == versionId && x.Code == normalized);
        if (except.HasValue) query = query.Where(x => x.Id != except.Value);
        if (await query.AnyAsync(ct)) throw new ConflictApplicationException(ErrorKeys.CertificationSchemeAlreadyExists);
    }
}

public sealed class UpdateCertificationSchemeCommandHandler(
    ICertificationSchemeRepository schemes, IReferentialVersionRepository versions,
    IReferentialRepository referentials, IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites, ITrainingProgramRepository programs, ICurrentUser current)
    : IRequestHandler<UpdateCertificationSchemeCommand, CertificationSchemeDto>
{
    public async Task<CertificationSchemeDto> Handle(UpdateCertificationSchemeCommand r, CancellationToken ct)
    {
        var (scheme, version, organizationId) = await SchemeLifecycleAccess.LoadAsync(r.SchemeId, r.Request.ExpectedVersion,
            schemes, versions, referentials, offerings, sites, programs, current, ct);
        version.RegisterCertificationChange();
        await SchemeLifecycleAccess.EnsureUniqueAsync(schemes, version.Id, r.Request.Code, scheme.Id, ct);
        scheme.UpdateIdentity(r.Request.Code, r.Request.Name, organizationId);
        return CertMap.Scheme(scheme);
    }
}

public sealed class DuplicateCertificationSchemeCommandHandler(
    ICertificationSchemeRepository schemes, IReferentialVersionRepository versions,
    IReferentialRepository referentials, IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites, ITrainingProgramRepository programs, ICurrentUser current)
    : IRequestHandler<DuplicateCertificationSchemeCommand, CertificationSchemeDto>
{
    public async Task<CertificationSchemeDto> Handle(DuplicateCertificationSchemeCommand r, CancellationToken ct)
    {
        var (scheme, version, organizationId) = await SchemeLifecycleAccess.LoadAsync(r.SchemeId, r.Request.ExpectedVersion,
            schemes, versions, referentials, offerings, sites, programs, current, ct);
        version.RegisterCertificationChange();
        await SchemeLifecycleAccess.EnsureUniqueAsync(schemes, version.Id, r.Request.Code, null, ct);
        var copy = scheme.Duplicate(r.Request.Code, r.Request.Name, organizationId);
        await schemes.AddAsync(copy, ct);
        return CertMap.Scheme(copy);
    }
}

public sealed class DeleteCertificationSchemeCommandHandler(
    ICertificationSchemeRepository schemes, IReferentialVersionRepository versions,
    IReferentialRepository referentials, IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites, ITrainingProgramRepository programs, ICurrentUser current,
    ICertificationExamSessionRepository sessions, ICertificationCandidateRepository candidates)
    : IRequestHandler<DeleteCertificationSchemeCommand, bool>
{
    public async Task<bool> Handle(DeleteCertificationSchemeCommand r, CancellationToken ct)
    {
        var (scheme, version, organizationId) = await SchemeLifecycleAccess.LoadAsync(r.SchemeId, r.ExpectedVersion,
            schemes, versions, referentials, offerings, sites, programs, current, ct);
        version.RegisterCertificationChange();
        if (scheme.Status != CertificationSchemeStatus.Draft)
            throw new ConflictApplicationException("CERTIFICATION_SCHEME_LOCKED");
        var used = await sessions.Query(false).AnyAsync(x => x.SchemeId == scheme.Id, ct);
        // Defensive guard for legacy/inconsistent data: no assessment may lose its definition.
        var stepIds = scheme.Steps.Select(x => x.Id).ToArray();
        if (!used && stepIds.Length > 0)
            used = await candidates.Query(false).AnyAsync(x => x.Assessments.Any(a => stepIds.Contains(a.StepDefinitionId)), ct);
        if (used) throw new ConflictApplicationException("CERTIFICATION_SCHEME_IN_USE");
        scheme.MarkDeleted(used, organizationId);
        // Existing EF relationships cascade to units and step definitions. The ICommand
        // pipeline saves them, the parent version and the outbox in one transaction.
        schemes.Remove(scheme);
        return true;
    }
}

public sealed class ArchiveCertificationSchemeCommandHandler(
    ICertificationSchemeRepository schemes, IReferentialVersionRepository versions,
    IReferentialRepository referentials, IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites, ITrainingProgramRepository programs, ICurrentUser current)
    : IRequestHandler<ArchiveCertificationSchemeCommand, CertificationSchemeDto>
{
    public async Task<CertificationSchemeDto> Handle(ArchiveCertificationSchemeCommand r, CancellationToken ct)
    {
        var (scheme, version, organizationId) = await SchemeLifecycleAccess.LoadAsync(r.SchemeId, r.ExpectedVersion,
            schemes, versions, referentials, offerings, sites, programs, current, ct);
        if (scheme.Status != CertificationSchemeStatus.Published)
            throw new ConflictApplicationException(ErrorKeys.CertificationSchemeNotPublished);
        var replacement = await schemes.Query(false).AnyAsync(x => x.ReferentialVersionId == version.Id
            && x.Id != scheme.Id && x.Status == CertificationSchemeStatus.Published
            && x.Units.Any() && x.Steps.Any(), ct);
        version.RegisterCertificationArchive(replacement);
        scheme.Archive(organizationId);
        return CertMap.Scheme(scheme);
    }
}
