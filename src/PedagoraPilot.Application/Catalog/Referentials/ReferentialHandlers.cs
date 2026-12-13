using PedagoraPilot.Application.Abstractions.Security;
using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;

namespace PedagoraPilot.Application.Catalog.Referentials;
public sealed record GetReferentialsQuery(Guid? ProgramId = null, Guid? SiteId = null) : IRequest<IReadOnlyCollection<ReferentialVersionDto>>;
public sealed class GetReferentialsQueryHandler(IReferentialRepository referentials, IReferentialVersionRepository versions, ITrainingProgramRepository programs, IProgramFamilyRepository families, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ICurrentUser current) : IRequestHandler<GetReferentialsQuery, IReadOnlyCollection<ReferentialVersionDto>>
{
    public async Task<IReadOnlyCollection<ReferentialVersionDto>> Handle(GetReferentialsQuery q, CancellationToken ct)
    {
        var organizationId = TenantScope.Organization(current);
        Guid[]? permittedProgramIds = null;
        if (q.SiteId.HasValue && !current.CanViewSite(q.SiteId.Value))
            return Array.Empty<ReferentialVersionDto>();
        if (organizationId.HasValue)
        {
            // Tenant-owned programs belong to the organization even before they are attached
            // to a site. Their initial referential/version is created with the program and must
            // therefore be visible immediately in the "Version source" selector.
            var tenantOwnedProgramIds = q.SiteId.HasValue || current.HasContextualScopeRestrictions
                ? Array.Empty<Guid>()
                : await programs.Query(false)
                    .Where(x => x.OrganizationId == organizationId.Value)
                    .Select(x => x.Id)
                    .ToArrayAsync(ct);

            var paths = await (from offering in offerings.Query(false)
                               join site in sites.Query(false) on offering.SiteId equals site.Id
                               where offering.IsActive && site.OrganizationId == organizationId.Value
                                   && (!q.SiteId.HasValue || site.Id == q.SiteId.Value)
                               select new { SiteId = site.Id, offering.ProgramId }).ToArrayAsync(ct);

            var offeredProgramIds = paths
                .Where(x => current.CanViewProgram(x.SiteId, x.ProgramId))
                .Select(x => x.ProgramId);

            permittedProgramIds = tenantOwnedProgramIds
                .Concat(offeredProgramIds)
                .Distinct()
                .ToArray();
        }
        if (!organizationId.HasValue && q.SiteId.HasValue)
        {
            var idPermitted = await offerings.Query(false)
                .Where(x => x.IsActive && x.SiteId == q.SiteId.Value)
                .Select(x => x.ProgramId).Distinct().ToArrayAsync(ct);
            permittedProgramIds = idPermitted;
        }
        var rs = await referentials.Query(false)
            .Where(x => (!q.ProgramId.HasValue || x.ProgramId == q.ProgramId)
                && (permittedProgramIds == null || permittedProgramIds.Contains(x.ProgramId))).ToListAsync(ct);
        if (rs.Count == 0)
            return Array.Empty<ReferentialVersionDto>();
        var referentialsById = rs.ToDictionary(x => x.Id);
        var ids = rs.Select(x => x.Id).ToArray();
        var vs = await versions.Query(false).Where(x => ids.Contains(x.ReferentialId)).OrderByDescending(x => x.EffectiveFrom).ToListAsync(ct);
        if (vs.Count == 0)
            return Array.Empty<ReferentialVersionDto>();
        var caps = await versions.GetCapabilitiesAsync(vs.Select(x => x.Id), ct);
        var programIds = rs.Select(x => x.ProgramId).Distinct().ToArray();
        var ps = await programs.Query(false).Where(x => programIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        // The referential list already has a referentials.view permission boundary.
        // Expose its family's public code here so ReadOnly does not need programs.view.
        var familyIds = ps.Values.Select(x => x.FamilyId).Distinct().ToArray();
        var familyCodes = await families.Query(false)
            .Where(x => familyIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Code })
            .ToDictionaryAsync(x => x.Id, x => x.Code, ct);
        return vs.Select(v =>
        {
            var referential = referentialsById[v.ReferentialId];
            var program = ps[referential.ProgramId];
            return ToDto(v, referential, program, caps.GetValueOrDefault(v.Id, Array.Empty<string>()),
                familyCodes.GetValueOrDefault(program.FamilyId));
        }).ToArray();
    }

    internal static ReferentialVersionDto ToDto(ReferentialVersion v, Referential r, TrainingProgram p, IReadOnlyCollection<string>? capabilities = null, string? familyCode = null) => new(v.Id, v.ExternalKey ?? v.Id.ToString(), r.Id, r.ProgramId, p.ExternalKey ?? p.Id.ToString(), r.Code, r.Name, v.VersionLabel, v.CertificationCode, v.Status.ToString().ToLowerInvariant(), v.EffectiveFrom, v.EffectiveTo, v.TotalHours, v.SheetCount, v.RequiredDocumentCount, capabilities ?? v.Capabilities, v.NotesKey, familyCode);
}

public sealed class CreateReferentialVersionCommandHandler(IReferentialRepository refs, IReferentialVersionRepository versions, ITrainingProgramRepository programs, IProgramFamilyRepository families, IDeaReferentialStructureRepository structures, ICurrentUser current,
    IProgramOfferingRepository offerings, ITrainingSiteRepository sites,
    ICompetencyDefinitionRepository competencies, IPedagogicalTopicRepository topics,
    IWorkplaceActivityDefinitionRepository activities, IWorkplaceDocumentRequirementRepository documents,
    ICertificationSchemeRepository schemes) : IRequestHandler<CreateReferentialVersionCommand, ReferentialVersionDto>
{
    public async Task<ReferentialVersionDto> Handle(CreateReferentialVersionCommand r, CancellationToken ct)
    {
        var rf = await refs.GetByIdAsync(r.ReferentialId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        var p = await programs.GetByIdAsync(rf.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        if (p.OrganizationId.HasValue)
            TenantScope.Ensure(current, p.OrganizationId.Value);
        else
            TenantScope.RequirePlatform(current);
        // Source-free initialization affects the whole training catalogue. A contextual
        // grant must not become an organization-wide write by omitting SourceVersionId.
        if (!r.SourceVersionId.HasValue && current.HasContextualScopeRestrictions)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (await versions.VersionExistsAsync(r.ReferentialId, r.Version.Trim(), ct))
            throw new ConflictApplicationException(ErrorKeys.ReferentialVersionAlreadyExists);

        var family = await families.GetByIdAsync(p.FamilyId, false, ct);
        // Creation requires Manage, not Publish. Never allow a combined operation
        // to bypass the dedicated publication permission and its validation.
        if (r.Publish)
            throw new ConflictApplicationException(r.SourceVersionId.HasValue
                ? ErrorKeys.ReferentialCloneDraftRequired : ErrorKeys.ReferentialReviewRequired);
        ReferentialVersion? source = null;
        if (r.SourceVersionId.HasValue)
        {
            // Authorize before reading source contents, including contextual grants.
            await TenantCatalogAccess.EnsureReferentialVersionAsync(current, r.SourceVersionId.Value,
                versions, refs, offerings, sites, programs, ct, manage: true);
            source = await versions.GetByIdAsync(r.SourceVersionId.Value, false, ct);
            if (source is null || source.ReferentialId != rf.Id)
                throw new ConflictApplicationException(ErrorKeys.ReferentialCloneSourceInvalid);
        }
        var caps = source is null ? r.EnabledModules :
            (await versions.GetCapabilitiesAsync(new[] { source.Id }, ct))
                .GetValueOrDefault(source.Id, Array.Empty<string>());
        var v = ReferentialVersion.CreateDraft(r.ReferentialId, r.Version, r.CertificationCode, r.EffectiveFrom,
            source?.TotalHours ?? r.TotalHours, source?.SheetCount ?? r.SheetCount,
            source?.RequiredDocumentCount ?? r.RequiredDocumentCount, caps,
            source is null ? r.NotesKey : source.NotesKey, source is null ? r.ExternalKey : null);
        if (source is not null)
        {
            if (string.Equals(source.CertificationCode, v.CertificationCode, StringComparison.OrdinalIgnoreCase))
                v.SetRegulatoryIdentity(source.Registry, source.QualificationLevel, source.Certifier, source.NsfCode,
                    source.Formacode, source.PreviousCertificationCode, source.OfficialSource, source.RegulatoryFrom, source.RegulatoryTo);
            if (source.TrainingRequirementsJson is not null) v.SetTrainingRequirements(source.GetTrainingRequirements());
            await ReferentialContentCopy.CopyAsync(source.Id, v.Id, competencies, topics, activities, documents,
                schemes, structures, ct);
        }
        else
        {
            await RoadReferentialInitialization.SeedNewDraftAsync(v, family?.Code, competencies, ct);
            await EcsrTemplateInitialization.FillAsync(v, family?.Code, v.Capabilities, topics, schemes, ct);
            await MotorcycleTemplateInitialization.FillAsync(v, family?.Code, v.Capabilities, schemes, ct);
            await HeavyVehicleTemplateInitialization.FillAsync(v, family?.Code, v.Capabilities, schemes, ct);
            await DeaTemplateInitialization.FillAsync(v, family?.Code, p.OrganizationId, structures, ct);
        }
        await versions.AddAsync(v, ct);
        return GetReferentialsQueryHandler.ToDto(v, rf, p);
    }
}

public sealed class PublishReferentialVersionCommandHandler(IReferentialRepository refs, IReferentialVersionRepository versions, ITrainingProgramRepository programs, IProgramFamilyRepository families, IDeaReferentialStructureRepository structures, ICompetencyDefinitionRepository competencies, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ICurrentUser current, IPedagogicalTopicRepository topics, ICertificationSchemeRepository schemes) : IRequestHandler<PublishReferentialVersionCommand, ReferentialVersionDto>
{
    public async Task<ReferentialVersionDto> Handle(PublishReferentialVersionCommand r, CancellationToken ct)
    {
        var v = await versions.GetByIdAsync(r.VersionId, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        var rf = await refs.GetByIdAsync(v.ReferentialId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        var p = await programs.GetByIdAsync(rf.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        if (p.OrganizationId.HasValue)
            TenantScope.Ensure(current, p.OrganizationId.Value);
        else
            TenantScope.RequirePlatform(current);
        await TenantCatalogAccess.EnsureReferentialVersionAsync(current, v.Id, versions, refs, offerings, sites, programs, ct, manage: true);
        if (v.Status != ReferentialVersionStatus.Draft)
            throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        var blockers = await ReferentialPublicationReadiness.ReadAsync(v, p, families, structures, versions, competencies, topics, schemes, ct);
        if (blockers.Count > 0) throw new ConflictApplicationException(blockers.First());
        var actives = await versions.Query(true).Where(x => x.ReferentialId == v.ReferentialId && x.Status == ReferentialVersionStatus.Active && x.Id != v.Id).ToListAsync(ct);
        // Validate all dates before touching any existing active version.
        if (actives.Any(old => v.EffectiveFrom <= old.EffectiveFrom))
            throw new ConflictApplicationException("REFERENTIAL_ARCHIVE_DATE_INVALID");
        foreach (var old in actives)
            old.Archive(v.EffectiveFrom.AddDays(-1));
        v.Publish(DateTime.UtcNow);
        return GetReferentialsQueryHandler.ToDto(v, rf, p);
    }
}

public sealed record GetReferentialVersionDetailsQuery(Guid VersionId) : IRequest<ReferentialVersionDetailsDto>;

public sealed class GetReferentialVersionDetailsQueryHandler(
    IReferentialVersionRepository versions,
    IReferentialRepository referentials,
    IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites,
    ITrainingProgramRepository programs,
    ICompetencyDefinitionRepository competencies,
    IPedagogicalTopicRepository topics,
    IWorkplaceActivityDefinitionRepository workplaceActivities,
    IWorkplaceDocumentRequirementRepository workplaceDocuments,
    ICertificationSchemeRepository certificationSchemes,
    ICohortRepository cohorts,
    IEnrollmentRepository enrollments,
    ICurrentUser current, IProgramFamilyRepository families, IDeaReferentialStructureRepository structures) : IRequestHandler<GetReferentialVersionDetailsQuery, ReferentialVersionDetailsDto>
{
    public async Task<ReferentialVersionDetailsDto> Handle(GetReferentialVersionDetailsQuery request, CancellationToken ct)
    {
        var version = await versions.GetByIdAsync(request.VersionId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        await TenantCatalogAccess.EnsureReferentialVersionAsync(current, request.VersionId, versions, referentials, offerings, sites, programs, ct);

        var definitions = await competencies.Query(false)
            .Where(x => x.ReferentialVersionId == request.VersionId && x.Active)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Code)
            .Select(x => new ReferentialCompetencyDetailDto(
                x.Id.Value,
                x.ParentId.HasValue ? x.ParentId.Value.Value : null,
                x.Code,
                x.Title,
                x.Kind.ToString(),
                x.SortOrder))
            .ToArrayAsync(ct);

        var topicCount = await topics.Query(false)
            .CountAsync(x => x.ReferentialVersionId == request.VersionId && x.Active, ct);

        var activityTypes = workplaceActivities.Query(false)
            .Where(x => x.ReferentialVersionId == request.VersionId && x.Active)
            .Select(x => x.PeriodTypeCode);
        var documentTypes = workplaceDocuments.Query(false)
            .Where(x => x.ReferentialVersionId == request.VersionId && x.Active)
            .Select(x => x.PeriodTypeCode);
        var periodTypes = await activityTypes.Concat(documentTypes)
            .Distinct()
            .OrderBy(x => x)
            .ToArrayAsync(ct);

        var scheme = await certificationSchemes.Query(false)
            .Include(x => x.Steps)
            .Where(x => x.ReferentialVersionId == request.VersionId && x.Status != CertificationSchemeStatus.Archived)
            .OrderByDescending(x => x.Status == CertificationSchemeStatus.Published)
            .ThenByDescending(x => x.EffectiveFrom)
            .FirstOrDefaultAsync(ct);

        var steps = scheme?.Steps
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Code)
            .Select(x => new ReferentialCertificationStepDetailDto(
                x.Id.Value, x.Code, x.Title, x.Kind.ToString(), x.DurationMinutes, x.SortOrder))
            .ToArray() ?? [];

        var organizationId = TenantScope.Organization(current);
        var cohortQuery = cohorts.Query(false).Where(x => x.ReferentialVersionId == request.VersionId);
        if (organizationId.HasValue)
            cohortQuery = cohortQuery.Where(x => x.OrganizationId == organizationId.Value);
        var cohortRows = await cohortQuery.OrderByDescending(x => x.StartDate).ToArrayAsync(ct);
        if (current.HasContextualScopeRestrictions && cohortRows.Length > 0)
        {
            var offeringIds = cohortRows.Select(x => x.ProgramOfferingId).Distinct().ToArray();
            var programByOffering = await offerings.Query(false)
                .Where(x => offeringIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.ProgramId, ct);
            cohortRows = cohortRows
                .Where(x => programByOffering.TryGetValue(x.ProgramOfferingId, out var programId)
                    && current.CanViewCohort(x.SiteId, programId, x.Id.Value))
                .ToArray();
        }
        var siteIds = cohortRows.Select(x => x.SiteId).Distinct().ToArray();
        var siteNames = siteIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await sites.Query(false).Where(x => siteIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var cohortIds = cohortRows.Select(x => x.Id).ToArray();
        var enrollmentCounts = cohortIds.Length == 0
            ? new Dictionary<PedagoraPilot.Domain.Identifiers.CohortId, int>()
            : await enrollments.Query(false)
                .Where(x => cohortIds.Contains(x.CohortId) && x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Active)
                .GroupBy(x => x.CohortId)
                .Select(g => new { CohortId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CohortId, x => x.Count, ct);
        var linkedCohorts = cohortRows.Select(x => new ReferentialLinkedCohortDto(
            x.Id.Value,
            x.ExternalKey ?? x.Id.Value.ToString(),
            x.Name,
            siteNames.GetValueOrDefault(x.SiteId, string.Empty),
            x.StartDate,
            x.EndDate,
            enrollmentCounts.GetValueOrDefault(x.Id, 0),
            x.Status.ToString().ToLowerInvariant())).ToArray();

        IReadOnlyCollection<string> blockers = [];
        if (version.Status == ReferentialVersionStatus.Draft)
        {
            var rf = await referentials.GetByIdAsync(version.ReferentialId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
            var program = await programs.GetByIdAsync(rf.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
            blockers = await ReferentialPublicationReadiness.ReadAsync(version, program, families, structures, versions, competencies, topics, certificationSchemes, ct);
        }
        return new ReferentialVersionDetailsDto(
            version.Id,
            topicCount,
            definitions,
            periodTypes,
            scheme?.Name ?? string.Empty,
            steps,
            linkedCohorts,
            version.GetTrainingRequirements().Volumes.Select(x => new TrainingVolumeRequirementDto(x.Code, x.Label, x.Category, x.Hours, x.Mandatory)).ToArray(),
            version.GetTrainingRequirements().Placements.Select(x => new TrainingPlacementRequirementDto(x.Code, x.Label, x.Hours, x.Mandatory, x.Objective)).ToArray(), blockers);
    }
}

