using FluentAssertions;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Catalog.Programs;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// Run only against the dedicated disposable PostgreSQL test database:
// PostgresFixture recreates the database on initialization.
[Collection(PostgresCollection.Name)]
public sealed class TenantProgramCatalogRegressionTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Catalogue_without_offering_is_visible_only_in_the_authorized_organization_scope()
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var otherOrganizationId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "QA family", "ph-book");
        TrainingProgram MakeProgram(Guid? org) => TrainingProgram.Create(family.Id,
            $"P{Guid.NewGuid():N}"[..12], "QA program", "desc", "ph-book", 120, [], organizationId: org);
        var draft = MakeProgram(organizationId);
        var linked = MakeProgram(organizationId);
        var otherSiteProgram = MakeProgram(organizationId);
        var inactiveOfferingProgram = MakeProgram(organizationId);
        var foreign = MakeProgram(otherOrganizationId);
        var shared = MakeProgram(null);
        var unusedShared = MakeProgram(null);
        var site = TrainingSite.Create(organizationId, $"S{Guid.NewGuid():N}"[..12], "Site A", "Nice");
        var otherSite = TrainingSite.Create(organizationId, $"S{Guid.NewGuid():N}"[..12], "Site B", "Nice");
        var foreignSite = TrainingSite.Create(otherOrganizationId, $"S{Guid.NewGuid():N}"[..12], "Foreign site", "Nice");
        var inactiveOffering = ProgramOffering.Create(site.Id, inactiveOfferingProgram.Id);
        inactiveOffering.SetActive(false);
        db.ProgramFamilies.Add(family);
        db.TrainingPrograms.AddRange(draft, linked, otherSiteProgram, inactiveOfferingProgram, foreign, shared, unusedShared);
        db.TrainingSites.AddRange(site, otherSite, foreignSite);
        db.ProgramOfferings.AddRange(ProgramOffering.Create(site.Id, linked.Id),
            ProgramOffering.Create(otherSite.Id, otherSiteProgram.Id), inactiveOffering,
            ProgramOffering.Create(foreignSite.Id, foreign.Id), ProgramOffering.Create(site.Id, shared.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        GetProgramsQueryHandler Handler(ICurrentUser user) => new(
            new TrainingProgramRepository(db), new ProgramFamilyRepository(db),
            new ProgramOfferingRepository(db), new TrainingSiteRepository(db),
            new ReferentialVersionRepository(db), new ReferentialRepository(db), user);
        var owner = Handler(new TestCurrentUser(organizationId));
        var ct = CancellationToken.None;
        var all = await owner.Handle(new GetProgramsQuery(organizationId), ct);
        all.Select(x => x.Id).Should().BeEquivalentTo(new[] { draft.Id, linked.Id, otherSiteProgram.Id, inactiveOfferingProgram.Id, shared.Id });
        var unlinked = all.Single(x => x.Id == draft.Id);
        unlinked.SiteKeys.Should().BeEmpty();
        unlinked.Status.Should().Be("draft");
        unlinked.CanViewWithoutOffering.Should().BeTrue();
        all.Single(x => x.Id == linked.Id).CanViewWithoutOffering.Should().BeTrue();
        all.Single(x => x.Id == shared.Id).CanViewWithoutOffering.Should().BeFalse();

        var atSite = await owner.Handle(new GetProgramsQuery(organizationId, site.Id), ct);
        atSite.Select(x => x.Id).Should().BeEquivalentTo(new[] { linked.Id, shared.Id });
        atSite.Should().OnlyContain(x => !x.CanViewWithoutOffering);

        var restricted = Handler(new TestCurrentUser(organizationId, restricted: true, siteId: site.Id, programId: linked.Id));
        var restrictedRows = await restricted.Handle(new GetProgramsQuery(organizationId), ct);
        restrictedRows.Should().ContainSingle(x => x.Id == linked.Id);
        restrictedRows.Should().OnlyContain(x => x.Id == linked.Id && !x.CanViewWithoutOffering);
        (await restricted.Handle(new GetProgramsQuery(organizationId, otherSite.Id), ct)).Should().BeEmpty();

        var emptyScope = Handler(new TestCurrentUser(organizationId, restricted: true));
        (await emptyScope.Handle(new GetProgramsQuery(organizationId), ct)).Should().BeEmpty();
        var otherTenant = Handler(new TestCurrentUser(otherOrganizationId));
        var foreignRows = await otherTenant.Handle(new GetProgramsQuery(otherOrganizationId), ct);
        foreignRows.Should().OnlyContain(x => x.Id == foreign.Id);
        foreignRows.Should().ContainSingle(x => x.Id == foreign.Id && x.CanViewWithoutOffering);
        Func<Task> crossTenant = () => owner.Handle(new GetProgramsQuery(otherOrganizationId), ct);
        await crossTenant.Should().ThrowAsync<ForbiddenApplicationException>();

        // The visibility correction must not track catalogue entities on a GET.
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    private sealed class TestCurrentUser(Guid organizationId, bool restricted = false,
        Guid? siteId = null, Guid? programId = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => null;
        public Guid? OrganizationId => organizationId;
        public string? Application => "pedagora";
        public string? Email => null;
        public string? DisplayName => null;
        public IReadOnlySet<string> Roles { get; } = new HashSet<string>();
        public IReadOnlySet<string> Permissions { get; } = new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => !restricted ? []
            : siteId.HasValue && programId.HasValue ? [new(ContextualScopeLevel.Program, siteId, programId)] : [];
        public bool HasContextualScopeRestrictions => restricted;
        public bool HasPermission(string permission) => false;
        public bool CanViewSite(Guid candidateSiteId) => !restricted || candidateSiteId == siteId;
        public bool CanManageSite(Guid candidateSiteId) => CanViewSite(candidateSiteId);
        public bool CanViewProgram(Guid candidateSiteId, Guid candidateProgramId) => !restricted || (candidateSiteId == siteId && candidateProgramId == programId);
        public bool CanManageProgram(Guid candidateSiteId, Guid candidateProgramId) => CanViewProgram(candidateSiteId, candidateProgramId);
        public bool CanViewCohort(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId) => CanViewProgram(candidateSiteId, candidateProgramId);
        public bool CanManageCohort(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId) => CanViewCohort(candidateSiteId, candidateProgramId, candidateCohortId);
        public bool CanViewExam(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId, Guid candidateExamId) => CanViewCohort(candidateSiteId, candidateProgramId, candidateCohortId);
        public bool CanManageExam(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId, Guid candidateExamId) => CanViewExam(candidateSiteId, candidateProgramId, candidateCohortId, candidateExamId);
    }
}
