using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PedagoraPilot.Application;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Learning.Documentary;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.IntegrationTests;

// The existing fixture recreates the PostgreSQL test DB. Never point it at STAGING/PROD.
[Collection(PostgresCollection.Name)]
public sealed class TopicDocumentaryClassificationIntegrationTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Existing_catalog_and_learner_reads_share_metadata_and_preserve_tenant_and_progress_boundaries()
    {
        await using var db = fixture.CreateContext();
        string Code(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..12];
        var org = Organization.Provision(Guid.NewGuid(), Code("O"), "Documentary QA", "FR", $"{Code("e")}@example.test", null);
        var site = TrainingSite.Create(org.Id, Code("S"), "QA site", "Nice");
        var family = await db.ProgramFamilies.SingleOrDefaultAsync(x => x.Code == "ROAD_EDUCATION");
        if (family is null)
        {
            family = ProgramFamily.Create("ROAD_EDUCATION", "Road education", "ph-car");
            db.ProgramFamilies.Add(family);
        }
        var program = TrainingProgram.Create(family.Id, Code("P"), "QA ECSR", "desc", "ph-book", 1190, ["sheets"], organizationId: org.Id);
        var offering = ProgramOffering.Create(site.Id, program.Id);
        var reference = Referential.Create(program.Id, Code("R"), "ECSR referential");
        var version = ReferentialVersion.CreateDraft(reference.Id, "1", "RNCP41862", new DateOnly(2026,1,1), 1190, 58, 0, ["sheets"]);
        version.Publish(DateTime.UtcNow);
        var newer = ReferentialVersion.CreateDraft(reference.Id, "2", "UNKNOWN", new DateOnly(2026,9,1), 1190, 1, 0, ["sheets"]);
        var cohort = Cohort.Create(org.Id, site.Id, offering.Id, version.Id, Code("C"), "Pinned QA cohort", new DateOnly(2026,2,1), new DateOnly(2026,8,31), 10, Guid.NewGuid(), "QA manager");
        var person = Person.Create("QA", "Learner", $"{Code("e")}@example.test", null, null);
        var identity = Guid.NewGuid();
        var learner = LearnerProfile.Create(person.Id, identity);
        var enrollment = Enrollment.Create(org.Id, learner.Id, cohort.Id, new DateOnly(2026,2,1));
        var topics = ImportTpEcsr58TopicsCommandHandler.BuildCatalog(version.Id).ToArray();
        var extra = PedagogicalTopic.Create(version.Id, "SHEET-059", 59, "Additional theme", "general", 20);
        var foreign = PedagogicalTopic.Create(newer.Id, "SHEET-002", 2, "New version only", "rules", 20);
        db.AddRange(org, site, program, offering, reference, version, newer, cohort, person, learner, enrollment, extra, foreign);
        db.PedagogicalTopics.AddRange(topics);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var services = new ServiceCollection().AddLogging().AddApplication().BuildServiceProvider();
        using var serviceScope = services.CreateScope();
        var mapper = serviceScope.ServiceProvider.GetRequiredService<IObjectMapper>();
        var programs = new TrainingProgramRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var references = new ReferentialRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var topicRepository = new PedagogicalTopicRepository(db);
        var progress = new LearnerTopicProgressRepository(db);
        var enrollments = new EnrollmentRepository(db);
        var cohorts = new CohortRepository(db);
        var profiles = new LearnerProfileRepository(db);
        var people = new PersonRepository(db);
        var classifier = new TopicDocumentaryClassifier(TopicDocumentaryCatalog.LoadDefault(), versions, references, programs, new ProgramFamilyRepository(db));
        var owner = new CurrentUser(org.Id, Guid.NewGuid());
        var student = new CurrentUser(org.Id, identity, true);
        var otherTenant = new CurrentUser(Guid.NewGuid(), Guid.NewGuid());
        var otherStudent = new CurrentUser(org.Id, Guid.NewGuid(), true);
        var ct = CancellationToken.None;

        GetPedagogicalTopicCatalogQueryHandler Catalogue(ICurrentUser user) => new(topicRepository, mapper, user, versions, references, offerings, sites, programs, classifier);
        GetLearnerTopicsQueryHandler Learner(ICurrentUser user) => new(enrollments, cohorts, offerings, topicRepository, progress, profiles, people, mapper, user, classifier);
        var definitions = await Catalogue(owner).Handle(new(version.Id), ct);
        Assert.Equal(59, definitions.Count);
        Assert.Equal(58, definitions.Count(x => x.DocumentaryClassification is not null));
        Assert.Null(definitions.Single(x => x.Number == 59).DocumentaryClassification);
        var counts = definitions.Where(x => x.DocumentaryClassification is not null).GroupBy(x => x.DocumentaryClassification!.Group.Code).ToDictionary(x => x.Key, x => x.Count());
        Assert.Equal(24, counts["FULL_REGULATORY"]);
        Assert.Equal(12, counts["MOSTLY_REGULATORY"]);
        Assert.Equal(10, counts["MIXED"]);
        Assert.Equal(6, counts["LOW_COVERAGE"]);
        Assert.Equal(6, counts["VERY_LOW_COVERAGE"]);
        Assert.Null(Assert.Single(await Catalogue(owner).Handle(new(newer.Id), ct)).DocumentaryClassification);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Catalogue(otherTenant).Handle(new(version.Id), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Learner(otherTenant).Handle(new(enrollment.Id), ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Learner(otherStudent).Handle(new(enrollment.Id), ct));

        var initial = await Learner(student).Handle(new(enrollment.Id), ct);
        Assert.Equal(59, initial.Count);
        Assert.All(initial, row => Assert.Equal(definitions.Single(x => x.Id == row.TopicId).DocumentaryClassification, row.DocumentaryClassification));
        Assert.All(initial, row => Assert.Equal("not_started", row.Status));
        Assert.DoesNotContain(initial, row => row.TopicId == foreign.Id.Value);
        Assert.Empty(db.ChangeTracker.Entries());

        var theme = topics.Single(x => x.Number == 10);
        var before = initial.Single(x => x.TopicId == theme.Id.Value).DocumentaryClassification;
        var save = new SaveTopicPreparationCommandHandler(enrollments, cohorts, topicRepository, progress, profiles, people, mapper, student, classifier);
        var prepared = await save.Handle(new(enrollment.Id, theme.Id, "QA preparation", true), ct);
        Assert.Equal("ready", prepared.Status);
        Assert.Equal(before, prepared.DocumentaryClassification);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        UpdateTopicProgressCommandHandler Evaluator(ICurrentUser user) => new(enrollments, cohorts, offerings, topicRepository, progress, mapper, user, classifier);
        var trainer = new CurrentUser(org.Id, Guid.NewGuid(), grants: [PedagoraPilotPermissionCodes.Sheets.View, PedagoraPilotPermissionCodes.Skills.Evaluate]);
        var readOnly = new CurrentUser(org.Id, Guid.NewGuid(), grants: [PedagoraPilotPermissionCodes.Sheets.View]);
        var request = new UpdateTopicProgressCommand(enrollment.Id, theme.Id, "validated", null, new DateOnly(2026,3,1), 20, null, null, null, null, null, []);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Evaluator(readOnly).Handle(request, ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Evaluator(student).Handle(request, ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Evaluator(otherTenant).Handle(request, ct));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(() => Evaluator(trainer).Handle(request with { Status = "not_started" }, ct));
        var rework = await Evaluator(trainer).Handle(request with { Status = "rework", Improvements = "QA revise" }, ct);
        Assert.Equal("rework", rework.Status);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var validated = await Evaluator(trainer).Handle(request, ct);
        Assert.Equal("validated", validated.Status);
        Assert.Equal(before, validated.DocumentaryClassification);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var final = await Learner(student).Handle(new(enrollment.Id), ct);
        Assert.Equal("validated", final.Single(x => x.TopicId == theme.Id.Value).Status);
        Assert.Equal(before, final.Single(x => x.TopicId == theme.Id.Value).DocumentaryClassification);
        Assert.Equal(59, final.Count);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    private sealed class CurrentUser(Guid organizationId, Guid userId, bool student = false, string[]? grants = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => userId;
        public Guid? OrganizationId => organizationId;
        public string? Application => "pedagora";
        public string? Email => null;
        public string? DisplayName => "QA";
        public IReadOnlySet<string> Roles { get; } = student ? new HashSet<string> { "PedagoraPilot.Student" } : new HashSet<string>();
        public IReadOnlySet<string> Permissions { get; } = new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => [];
        public bool HasContextualScopeRestrictions => false;
        public bool HasPermission(string permission) => grants is null || grants.Contains(permission, StringComparer.OrdinalIgnoreCase);
        public bool CanViewSite(Guid siteId) => true;
        public bool CanManageSite(Guid siteId) => !student;
        public bool CanViewProgram(Guid siteId, Guid programId) => true;
        public bool CanManageProgram(Guid siteId, Guid programId) => !student;
        public bool CanViewCohort(Guid siteId, Guid programId, Guid cohortId) => true;
        public bool CanManageCohort(Guid siteId, Guid programId, Guid cohortId) => !student;
        public bool CanViewExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => true;
        public bool CanManageExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => !student;
    }
}
