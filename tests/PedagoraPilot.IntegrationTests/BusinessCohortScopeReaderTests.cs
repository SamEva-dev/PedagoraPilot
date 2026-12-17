using PedagoraPilot.Application.Access.Assignments;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using PedagoraPilot.Infrastructure.Persistence;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// Uses the existing disposable Postgres fixture. Never point PEDAGORA_TEST_DB at STAGING/production.
[Collection(PostgresCollection.Name)]
public sealed class BusinessCohortScopeReaderTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Trainer_assignment_is_tenant_bound_and_revocation_applies_on_the_next_read()
    {
        await using var db = fixture.CreateContext();
        var org = Guid.NewGuid(); var otherOrg = Guid.NewGuid(); var user = Guid.NewGuid();
        var member = OrganizationMember.Create(org, user, Email(), "QA", "Trainer");
        var otherMember = OrganizationMember.Create(otherOrg, user, Email(), "QA", "Trainer");
        var a = AddCohort(db, org); var b = AddCohort(db, org); var foreign = AddCohort(db, otherOrg);
        var assignment = CohortTrainerAssignment.Create(org, a.Cohort.Id, member.Id, user);
        var otherAssignment = CohortTrainerAssignment.Create(otherOrg, foreign.Cohort.Id, otherMember.Id, user);
        // Bad historical row: tenant A assignment pointing at a tenant B cohort.
        var invalid = CohortTrainerAssignment.Create(org, foreign.Cohort.Id, member.Id, user);
        db.OrganizationMembers.AddRange(member, otherMember);
        db.CohortTrainerAssignments.AddRange(assignment, otherAssignment, invalid);
        await db.SaveChangesAsync();
        var reader = Reader(db);
        var scope = Assert.Single(await reader.ReadAsync(org, user, false, CancellationToken.None));
        Assert.Equal(new ContextualScopeAssignment(ContextualScopeLevel.Cohort, a.Site.Id, a.Program.Id, a.Cohort.Id.Value), scope);
        Assert.NotEqual<Guid?>(b.Cohort.Id.Value, scope.CohortId);
        Assert.Empty(await reader.ReadAsync(org, Guid.NewGuid(), false, CancellationToken.None));
        assignment.Deactivate();
        await db.SaveChangesAsync();
        Assert.Empty(await reader.ReadAsync(org, user, false, CancellationToken.None));
        Assert.Single(await reader.ReadAsync(otherOrg, user, false, CancellationToken.None));
    }

    [Fact]
    public async Task Student_requires_own_active_enrollment_and_active_offering()
    {
        await using var db = fixture.CreateContext();
        var org = Guid.NewGuid(); var user = Guid.NewGuid();
        var member = OrganizationMember.Create(org, user, Email(), "QA", "Student");
        var a = AddCohort(db, org); var b = AddCohort(db, org);
        var person = Person.Create("QA", "Student", Email(), null, null);
        var learner = LearnerProfile.Create(person.Id, user);
        var enrollment = Enrollment.Create(org, learner.Id, a.Cohort.Id, a.Cohort.StartDate);
        var otherPerson = Person.Create("QA", "Other", Email(), null, null);
        var otherLearner = LearnerProfile.Create(otherPerson.Id, Guid.NewGuid());
        var otherEnrollment = Enrollment.Create(org, otherLearner.Id, b.Cohort.Id, b.Cohort.StartDate);
        db.OrganizationMembers.Add(member);
        db.People.AddRange(person, otherPerson);
        db.LearnerProfiles.AddRange(learner, otherLearner);
        db.Enrollments.AddRange(enrollment, otherEnrollment);
        await db.SaveChangesAsync();
        var reader = Reader(db);
        var scope = Assert.Single(await reader.ReadAsync(org, user, true, CancellationToken.None));
        Assert.Equal<Guid?>(a.Cohort.Id.Value, scope.CohortId);
        a.Offering.SetActive(false);
        await db.SaveChangesAsync();
        Assert.Empty(await reader.ReadAsync(org, user, true, CancellationToken.None));
        a.Offering.SetActive(true);
        enrollment.ChangeStatus(EnrollmentStatus.Suspended);
        await db.SaveChangesAsync();
        Assert.Empty(await reader.ReadAsync(org, user, true, CancellationToken.None));
    }

    [Fact]
    public async Task Viewer_requires_own_active_assignment_and_never_uses_trainer_assignment()
    {
        await using var db = fixture.CreateContext();
        var org = Guid.NewGuid(); var foreignOrg = Guid.NewGuid(); var user = Guid.NewGuid();
        var member = OrganizationMember.Create(org, user, Email(), "QA", "Viewer");
        var a = AddCohort(db, org); var b = AddCohort(db, org); var foreign = AddCohort(db, foreignOrg);
        db.OrganizationMembers.Add(member);
        db.ReadOnlyProfiles.Add(new ReadOnlyProfile(Guid.NewGuid(), member.Id, org));
        db.CohortTrainerAssignments.Add(CohortTrainerAssignment.Create(org, b.Cohort.Id, member.Id, user));
        await db.SaveChangesAsync();
        var reader = Reader(db);
        Assert.Empty(await reader.ReadAsync(org, user, false, CancellationToken.None, isViewer: true));
        var assignment = CohortViewerAssignment.Create(org, a.Cohort.Id, member.Id, user);
        db.CohortViewerAssignments.AddRange(assignment, CohortViewerAssignment.Create(org, foreign.Cohort.Id, member.Id, user));
        await db.SaveChangesAsync();
        var scope = Assert.Single(await reader.ReadAsync(org, user, false, CancellationToken.None, isViewer: true));
        Assert.Equal<Guid?>(a.Cohort.Id.Value, scope.CohortId);
        assignment.Deactivate();
        await db.SaveChangesAsync();
        Assert.Empty(await reader.ReadAsync(org, user, false, CancellationToken.None, isViewer: true));
    }

    [Fact]
    public async Task Site_direction_requires_active_responsibility_without_any_cohort_and_is_tenant_bound()
    {
        await using var db = fixture.CreateContext();
        var org = Guid.NewGuid(); var otherOrg = Guid.NewGuid(); var user = Guid.NewGuid();
        var member = OrganizationMember.Create(org, user, Email(), "QA", "Director");
        var profile = new SiteDirectionProfile(Guid.NewGuid(), member.Id, org);
        db.OrganizationMembers.Add(member);
        db.SiteDirectionProfiles.Add(profile);
        var active = TrainingSite.Create(org, Code("S"), "Managed", "Nice");
        var attention = TrainingSite.Create(org, Code("S"), "Attention", "Nice", status: TrainingSiteStatus.Attention);
        var inactive = TrainingSite.Create(org, Code("S"), "Inactive", "Nice", status: TrainingSiteStatus.Inactive);
        var unrelated = TrainingSite.Create(org, Code("S"), "Other", "Nice");
        var foreign = TrainingSite.Create(otherOrg, Code("S"), "Foreign", "Nice");
        foreach (var site in new[] { active, attention, inactive, foreign }) site.AssignManager(user, "QA Director");
        db.TrainingSites.AddRange(active, attention, inactive, unrelated, foreign);
        await db.SaveChangesAsync();
        var reader = Reader(db);
        var ids = await reader.ReadManagedSiteIdsAsync(org, user, CancellationToken.None);
        Assert.Equal(new[] { active.Id, attention.Id }.Order().ToArray(), ids.Order().ToArray());
        Assert.Empty(await reader.ReadManagedSiteIdsAsync(otherOrg, user, CancellationToken.None));
        active.AssignManager(Guid.NewGuid(), "Replacement");
        await db.SaveChangesAsync();
        Assert.Equal(attention.Id, Assert.Single(await reader.ReadManagedSiteIdsAsync(org, user, CancellationToken.None)));
        profile.SetActive(false);
        await db.SaveChangesAsync();
        Assert.Empty(await reader.ReadManagedSiteIdsAsync(org, user, CancellationToken.None));
    }

    [Fact]
    public async Task Directory_filters_by_cohort_and_tenant_before_returning_personal_data()
    {
        await using var db = fixture.CreateContext();
        var org = Guid.NewGuid(); var foreignOrg = Guid.NewGuid();
        var a = AddCohort(db, org); var b = AddCohort(db, org); var foreign = AddCohort(db, foreignOrg);
        var learnerA = AddLearner(org, a.Cohort);
        var learnerB = AddLearner(org, b.Cohort);
        var learnerForeign = AddLearner(foreignOrg, foreign.Cohort);
        await db.SaveChangesAsync();

        GetLearnerDirectoryQueryHandler Handler(ICurrentUser user) => new(
            new OrganizationMemberRepository(db), new EnrollmentRepository(db),
            new LearnerProfileRepository(db), new PersonRepository(db), new CohortRepository(db),
            new ProgramOfferingRepository(db), user);
        var scoped = await Handler(new DirectoryUser(org, a.Cohort.Id.Value, true))
            .Handle(new GetLearnerDirectoryQuery(), CancellationToken.None);
        Assert.Equal(learnerA, Assert.Single(scoped).LearnerProfileId);
        Assert.Empty(await Handler(new DirectoryUser(org, null, true))
            .Handle(new GetLearnerDirectoryQuery(), CancellationToken.None));
        Assert.Empty(await Handler(new DirectoryUser(org, foreign.Cohort.Id.Value, true))
            .Handle(new GetLearnerDirectoryQuery(), CancellationToken.None));

        var full = await Handler(new DirectoryUser(org, null, false))
            .Handle(new GetLearnerDirectoryQuery(), CancellationToken.None);
        Assert.Equal(2, full.Count);
        Assert.Contains(full, x => x.LearnerProfileId == learnerA);
        Assert.Contains(full, x => x.LearnerProfileId == learnerB);
        Assert.DoesNotContain(full, x => x.LearnerProfileId == learnerForeign);

        Guid AddLearner(Guid tenant, Cohort cohort)
        {
            var person = Person.Create("QA", "Learner", Email(), null, null);
            var learner = LearnerProfile.Create(person.Id, Guid.NewGuid());
            db.People.Add(person);
            db.LearnerProfiles.Add(learner);
            db.Enrollments.Add(Enrollment.Create(tenant, learner.Id, cohort.Id, cohort.StartDate));
            return learner.Id.Value;
        }
    }

    private sealed class DirectoryUser(Guid org, Guid? cohort, bool restricted) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => null;
        public Guid? OrganizationId => org;
        public string? Application => "pedagora-pilot";
        public string? Email => null;
        public string? DisplayName => null;
        public IReadOnlySet<string> Roles { get; } = new HashSet<string>();
        public IReadOnlySet<string> Permissions { get; } = new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => [];
        public bool HasContextualScopeRestrictions => restricted;
        public bool HasPermission(string permission) => true;
        public bool CanViewSite(Guid id) => true;
        public bool CanManageSite(Guid id) => false;
        public bool CanViewProgram(Guid site, Guid program) => true;
        public bool CanManageProgram(Guid site, Guid program) => false;
        public bool CanViewCohort(Guid site, Guid program, Guid id) => !restricted || cohort == id;
        public bool CanManageCohort(Guid site, Guid program, Guid id) => false;
        public bool CanViewExam(Guid site, Guid program, Guid id, Guid exam) => false;
        public bool CanManageExam(Guid site, Guid program, Guid id, Guid exam) => false;
    }

    private static BusinessCohortScopeReader Reader(PedagoraPilotDbContext db) => new(
        new OrganizationMemberRepository(db), new LearnerProfileRepository(db), new EnrollmentRepository(db),
        new CohortTrainerAssignmentRepository(db), new CohortRepository(db), new ProgramOfferingRepository(db),
        new TrainingSiteRepository(db), new TrainingProgramRepository(db), new CohortViewerAssignmentRepository(db));

    private static (TrainingSite Site, TrainingProgram Program, ProgramOffering Offering, Cohort Cohort) AddCohort(PedagoraPilotDbContext db, Guid org)
    {
        var family = ProgramFamily.Create(Code("F"), "Test family", "ph-book");
        var program = TrainingProgram.Create(family.Id, Code("P"), "Test program", "desc", "ph-book", 100, [], organizationId: org);
        var site = TrainingSite.Create(org, Code("S"), "Test site", "Nice");
        var offering = ProgramOffering.Create(site.Id, program.Id);
        var cohort = Cohort.Create(org, site.Id, offering.Id, Guid.NewGuid(), Code("C"), "Test cohort",
            new DateOnly(2027, 1, 1), new DateOnly(2027, 2, 1), 10, Guid.NewGuid(), "QA");
        db.ProgramFamilies.Add(family);
        db.TrainingPrograms.Add(program);
        db.TrainingSites.Add(site);
        db.ProgramOfferings.Add(offering);
        db.Cohorts.Add(cohort);
        return (site, program, offering, cohort);
    }

    private static string Code(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..12];
    private static string Email() => $"qa-{Guid.NewGuid():N}@example.test";
}
