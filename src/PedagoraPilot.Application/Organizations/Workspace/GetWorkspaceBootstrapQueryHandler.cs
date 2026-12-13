using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Catalog.Programs;
using PedagoraPilot.Application.Training.Cohorts;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Contracts.Workspace;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Organizations.Workspace;

public sealed class GetWorkspaceBootstrapQueryHandler(
    IOrganizationRepository organizations,
    ITrainingSiteRepository sites,
    ITrainingProgramRepository programs,
    IProgramFamilyRepository families,
    IProgramOfferingRepository offerings,
    IReferentialRepository referentials,
    IReferentialVersionRepository versions,
    ICohortRepository cohorts,
    IEnrollmentRepository enrollments,
    ILearnerProfileRepository learnerProfiles,
    IPersonRepository people,
    IObjectMapper mapper,
    ICurrentUser currentUser)
    : IRequestHandler<GetWorkspaceBootstrapQuery, WorkspaceBootstrapDto>
{
    public async Task<WorkspaceBootstrapDto> Handle(
        GetWorkspaceBootstrapQuery _,
        CancellationToken ct)
    {
        var orgQuery = organizations.Query(false);

        // Fail closed: every non-platform caller must carry a signed organization claim.
        // Only a platform administrator is allowed to bootstrap across tenants.
        var scopedOrganizationId = TenantScope.Organization(currentUser);
        if (scopedOrganizationId.HasValue)
            orgQuery = orgQuery.Where(x => x.Id == scopedOrganizationId.Value);

        var orgs = await orgQuery
            .OrderBy(x => x.LegalName)
            .ToListAsync(ct);

        var organizationIds = orgs.Select(x => x.Id).ToArray();

        var ss = organizationIds.Length == 0
            ? []
            : await sites.Query(false)
                .Where(x =>
                    (x.Status == PedagoraPilot.Domain.Organizations.TrainingSiteStatus.Active ||
                     x.Status == PedagoraPilot.Domain.Organizations.TrainingSiteStatus.Attention) &&
                    organizationIds.Contains(x.OrganizationId))
                .OrderBy(x => x.Name)
                .ToListAsync(ct);

        if (currentUser.HasContextualScopeRestrictions)
            ss = ss.Where(x => currentUser.CanViewSite(x.Id)).ToList();

        // Keep the operational hierarchy unchanged. Administrative visibility is
        // separately scoped and must never enable an inactive context.
        var inactiveSites = organizationIds.Length == 0 ||
            (!currentUser.HasPermission(PedagoraPilotPermissionCodes.Sites.View) &&
             !currentUser.HasPermission(PedagoraPilotPermissionCodes.Sites.Manage))
            ? []
            : await sites.Query(false)
                .Where(x => organizationIds.Contains(x.OrganizationId) &&
                    (x.Status == Domain.Organizations.TrainingSiteStatus.Inactive ||
                     x.Status == Domain.Organizations.TrainingSiteStatus.Archived))
                .OrderBy(x => x.Name).ToListAsync(ct);
        if (currentUser.HasContextualScopeRestrictions)
            inactiveSites = inactiveSites.Where(x => currentUser.CanViewSite(x.Id)).ToList();

        var siteIds = ss.Select(x => x.Id).ToArray();

        var oo = siteIds.Length == 0
            ? []
            : await offerings.Query(false)
                .Where(x => x.IsActive && siteIds.Contains(x.SiteId))
                .ToListAsync(ct);

        if (currentUser.HasContextualScopeRestrictions)
            oo = oo.Where(x => currentUser.CanViewProgram(x.SiteId, x.ProgramId)).ToList();

        var visibleProgramIds = oo.Select(x => x.ProgramId).Distinct().ToArray();

        var pp = visibleProgramIds.Length == 0
            ? []
            : await programs.Query(false)
                .Where(x => visibleProgramIds.Contains(x.Id))
                .OrderBy(x => x.Name)
                .ToListAsync(ct);

        var caps = await programs.GetCapabilitiesAsync(pp.Select(x => x.Id), ct);

        var ff = pp.Count == 0
            ? new Dictionary<Guid, string>()
            : await families.Query(false)
                .Where(x => pp.Select(p => p.FamilyId).Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Code, ct);

        var rr = visibleProgramIds.Length == 0
            ? []
            : await referentials.Query(false)
                .Where(x => visibleProgramIds.Contains(x.ProgramId))
                .ToListAsync(ct);

        var referentialIds = rr.Select(x => x.Id).ToArray();

        var vv = referentialIds.Length == 0
            ? []
            : await versions.Query(false)
                .Where(x =>
                    referentialIds.Contains(x.ReferentialId) &&
                    x.Status == ReferentialVersionStatus.Active)
                .OrderByDescending(x => x.EffectiveFrom)
                .ToListAsync(ct);

        var cc = organizationIds.Length == 0
            ? []
            : await cohorts.Query(false)
                .Where(x => organizationIds.Contains(x.OrganizationId))
                .OrderByDescending(x => x.StartDate)
                .ToListAsync(ct);

        if (currentUser.HasContextualScopeRestrictions)
        {
            var offeringPrograms = oo.ToDictionary(x => x.Id, x => x.ProgramId);
            cc = cc.Where(x => offeringPrograms.TryGetValue(x.ProgramOfferingId, out var programId)
                && currentUser.CanViewCohort(x.SiteId, programId, x.Id.Value)).ToList();
        }

        // A student may belong to an organization containing many cohorts. Membership
        // in that organization does NOT imply an enrollment in any arbitrary cohort.
        // Restore and expose only cohorts backed by their own enrollment records.
        PedagoraPilot.Domain.Training.Enrollment? learnerDefaultEnrollment = null;
        if (PedagoraPilot.Application.Training.Learners.LearnerSelfAccess.Applies(currentUser))
        {
            var self = await PedagoraPilot.Application.Training.Learners.LearnerSelfAccess
                .ResolveProfileAsync(learnerProfiles, people, currentUser, ct);
            if (self is null)
            {
                cc = [];
            }
            else
            {
                var visibleCohortIds = cc.Select(x => x.Id).ToArray();
                // Query a single learner first. Comparing strongly typed CohortId
                // values in an EF Contains expression is provider-dependent;
                // filter the already-scoped learner records in memory.
                var ownEnrollments = (await enrollments.Query(false)
                    .Where(x => x.LearnerProfileId == self.Id)
                    .ToListAsync(ct))
                    .Where(x => visibleCohortIds.Contains(x.CohortId)
                        && x.Status != PedagoraPilot.Domain.Training.EnrollmentStatus.Withdrawn
                        && x.Status != PedagoraPilot.Domain.Training.EnrollmentStatus.Cancelled)
                    .OrderByDescending(x => x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Active)
                    .ThenByDescending(x => x.EnrolledOn)
                    .ToList();
                var enrolledCohortIds = ownEnrollments.Select(x => x.CohortId).ToHashSet();
                cc = cc.Where(x => enrolledCohortIds.Contains(x.Id)).ToList();
                learnerDefaultEnrollment = ownEnrollments.FirstOrDefault();
            }
        }

        var orgDtos = orgs.Select(x =>
            new WorkspaceOrganizationDto(
                x.Id,
                $"org-{x.Code.Value.ToLowerInvariant()}",
                x.Code.Value,
                x.LegalName,
                string.IsNullOrWhiteSpace(x.ShortName) ? x.LegalName : x.ShortName,
                x.City ?? string.Empty,
                x.Status == Domain.Organizations.OrganizationStatus.Active,
                x.PrimaryColor ?? string.Empty,
                x.SecondaryColor ?? string.Empty, x.CountryCode))
            .ToArray();

        WorkspaceSiteDto ToSiteDto(Domain.Organizations.TrainingSite x)
        {
            var o = orgs.First(y => y.Id == x.OrganizationId);
            return new WorkspaceSiteDto(
                x.Id,
                x.ExternalKey ?? x.Id.ToString(),
                x.OrganizationId,
                $"org-{o.Code.Value.ToLowerInvariant()}",
                x.Code.Value,
                x.Name,
                x.City,
                x.Address,
                x.PostalCode,
                x.Phone,
                x.Email,
                x.Manager,
                x.IsActive ? x.Status.ToString().ToLowerInvariant() : "inactive",
                x.IsActive, x.ManagerAuthGateUserId);
        }
        var siteDtos = ss.Select(ToSiteDto).ToArray();

        var programDtos = pp.Select(p =>
        {
            var siteKeys = oo
                .Where(o => o.ProgramId == p.Id)
                .Select(o =>
                    ss.FirstOrDefault(s => s.Id == o.SiteId)?.ExternalKey
                    ?? o.SiteId.ToString())
                .ToArray();

            var rf = rr.FirstOrDefault(x => x.ProgramId == p.Id);
            var rv = rf is null
                ? null
                : vv.FirstOrDefault(x => x.ReferentialId == rf.Id);

            return ProgramDtoFactory.Create(
                p,
                ff.GetValueOrDefault(p.FamilyId, "OTHER"),
                siteKeys,
                rv?.VersionLabel,
                caps.GetValueOrDefault(p.Id, Array.Empty<string>()));
        }).ToArray();

        var offeringDtos = oo.Select(o =>
        {
            var s = ss.First(x => x.Id == o.SiteId);
            var p = pp.First(x => x.Id == o.ProgramId);

            return new ProgramOfferingDto(
                o.Id,
                o.Id.ToString(),
                o.SiteId,
                s.ExternalKey ?? s.Id.ToString(),
                o.ProgramId,
                p.ExternalKey ?? p.Id.ToString(),
                o.IsActive);
        }).ToArray();

        var cohortDtos = new List<PedagoraPilot.Contracts.Training.CohortDto>(cc.Count);
        foreach (var cohort in cc)
        {
            var count = await enrollments.CountActiveByCohortAsync(cohort.Id, ct);
            cohortDtos.Add(CreateCohortCommandHandler.ToDto(cohort, count, mapper));
        }

        var firstOrg = orgs.FirstOrDefault();
        var firstSite = firstOrg is null
            ? null
            : ss.FirstOrDefault(x => x.OrganizationId == firstOrg.Id);
        var firstOffer = firstSite is null
            ? null
            : oo.FirstOrDefault(x => x.SiteId == firstSite.Id);
        var firstCohort = learnerDefaultEnrollment is not null
            ? cc.FirstOrDefault(x => x.Id == learnerDefaultEnrollment.CohortId)
            : firstOffer is null ? null : cc.FirstOrDefault(x => x.ProgramOfferingId == firstOffer.Id);
        if (PedagoraPilot.Application.Training.Learners.LearnerSelfAccess.Applies(currentUser)
            && learnerDefaultEnrollment is null)
        {
            firstCohort = null;
        }
        if (learnerDefaultEnrollment is not null && firstCohort is not null)
        {
            firstOffer = oo.FirstOrDefault(x => x.Id == firstCohort.ProgramOfferingId);
            firstSite = firstOffer is null ? null : ss.FirstOrDefault(x => x.Id == firstOffer.SiteId);
            firstOrg = firstSite is null ? null : orgs.FirstOrDefault(x => x.Id == firstSite.OrganizationId);
        }

        return new WorkspaceBootstrapDto(
            orgDtos,
            siteDtos,
            programDtos,
            offeringDtos,
            cohortDtos,
            firstOrg is null
                ? null
                : new WorkspaceSelectionDto(
                    firstOrg.Id,
                    firstSite?.Id,
                    firstOffer?.ProgramId,
                    firstCohort?.Id.Value))
        { InactiveSites = inactiveSites.Select(ToSiteDto).ToArray() };
    }
}
