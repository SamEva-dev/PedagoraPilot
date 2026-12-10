using System.Security.Cryptography;
using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PedagoraPilot.Application;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Behaviors;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Documents;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using PedagoraPilot.Infrastructure.Storage;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class DocumentUploadStrongIdRegressionTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upload_with_cohort_and_enrollment_owner_persists_and_student_can_read(bool includeSite)
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "QA family", "ph-book");
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "QA training", "desc", "ph-book", 120, [], organizationId: organizationId);
        var site = TrainingSite.Create(organizationId, $"S{Guid.NewGuid():N}"[..12], "QA site", "Nice");
        var offering = ProgramOffering.Create(site.Id, program.Id);
        var cohort = Cohort.Create(organizationId, site.Id, offering.Id, Guid.NewGuid(), $"C{Guid.NewGuid():N}"[..12], "QA cohort", new DateOnly(2026, 9, 1), new DateOnly(2027, 3, 1), 10, Guid.NewGuid(), "QA manager");
        var person = Person.Create("QA", "Student", $"qa-{Guid.NewGuid():N}@example.org", null, null);
        var profile = LearnerProfile.Create(person.Id, studentId);
        var enrollment = Enrollment.Create(organizationId, profile.Id, cohort.Id, cohort.StartDate);
        db.AddRange(family, program, site, offering, cohort, person, profile, enrollment);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var services = new ServiceCollection().AddLogging().AddApplication().BuildServiceProvider();
        using var scope = services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<IObjectMapper>();
        var root = Path.Combine(Path.GetTempPath(), $"pedagora-task63-{Guid.NewGuid():N}");
        var options = Options.Create(new ObjectStorageOptions { RootPath = root });
        var storage = new FileSystemObjectStorage(options);
        var documents = new DocumentRepository(db);
        var cohorts = new CohortRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var enrollments = new EnrollmentRepository(db);
        var profiles = new LearnerProfileRepository(db);
        var owner = new TestUser(organizationId);
        var access = new DocumentContextualAccess(offerings, cohorts, owner);
        var upload = new UploadDocumentCommandHandler(documents, storage, new NoOpFileSecurityScanner(), new DocumentStoragePolicy(options), mapper, owner,
            new TransactionCompensation(), access, new TrainingSiteRepository(db), cohorts, enrollments, new WorkplacePeriodRepository(db), new CertificationCandidateRepository(db), offerings);
        var bytes = "%PDF-1.4\n% QA fixture\n%%EOF\n"u8.ToArray();
        try
        {
            using var cohortContent = new MemoryStream(bytes);
            using var studentContent = new MemoryStream(bytes);
            var cohortDoc = await upload.Handle(new("QA cohort", null, "Course", "Staff", "Cohort", cohort.Id.Value, includeSite ? site.Id : null, program.Id, cohort.Id.Value, "QA", "qa.pdf", "application/pdf", bytes.Length, cohortContent), CancellationToken.None);
            var studentDoc = await upload.Handle(new("QA student", null, "Student", "Student", "Enrollment", enrollment.Id.Value, includeSite ? site.Id : null, program.Id, cohort.Id.Value, "QA", "qa.pdf", "application/pdf", bytes.Length, studentContent), CancellationToken.None);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var studentDocumentId = new DocumentId(studentDoc.Id);
            var stored = await db.Documents.Include(x => x.Versions).SingleAsync(x => x.Id == studentDocumentId);
            var version = Assert.Single(stored.Versions);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), version.Sha256);
            Assert.True(await storage.ExistsAsync(version.StorageKey));

            var student = new TestUser(organizationId, studentId);
            var studentAccess = new DocumentContextualAccess(offerings, cohorts, student);
            var list = new GetDocumentsQueryHandler(documents, studentAccess, profiles, enrollments, mapper, student);
            var visible = await list.Handle(new(cohort.Id.Value, null, null, null), CancellationToken.None);
            Assert.Contains(visible, x => x.Id == studentDoc.Id);
            Assert.DoesNotContain(visible, x => x.Id == cohortDoc.Id);
            var detail = new GetDocumentQueryHandler(documents, studentAccess, profiles, enrollments, mapper, student);
            Assert.Equal(studentDoc.Id, (await detail.Handle(new(new DocumentId(studentDoc.Id)), CancellationToken.None)).Id);
            await Assert.ThrowsAsync<ForbiddenApplicationException>(() => detail.Handle(new(new DocumentId(cohortDoc.Id)), CancellationToken.None));
            var download = new DownloadDocumentQueryHandler(documents, studentAccess, profiles, enrollments, storage, student);
            var file = await download.Handle(new(new DocumentId(studentDoc.Id)), CancellationToken.None);
            await using var content = file.Content;
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("foreign-cohort")]
    [InlineData("wrong-site")]
    [InlineData("Cohort")]
    [InlineData("Enrollment")]
    [InlineData("WorkplacePeriod")]
    [InlineData("CertificationCandidate")]
    public async Task Invalid_target_or_owner_is_forbidden_before_any_write(string scenario)
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var site = TrainingSite.Create(organizationId, $"S{Guid.NewGuid():N}"[..12], "QA site", "Nice");
        var cohort = Cohort.Create(scenario == "foreign-cohort" ? Guid.NewGuid() : organizationId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), $"C{Guid.NewGuid():N}"[..12], "QA cohort", new DateOnly(2026, 9, 1), new DateOnly(2027, 3, 1), 10, Guid.NewGuid(), "QA manager");
        db.AddRange(site, cohort);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var owner = new TestUser(organizationId);
        var cohorts = new CohortRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var access = new DocumentContextualAccess(offerings, cohorts, owner);
        // No storage, scanner, policy or mapper: a refusal must occur before any of them is called.
        var upload = new UploadDocumentCommandHandler(new DocumentRepository(db), null!, null!, null!, null!, owner, new TransactionCompensation(), access,
            new TrainingSiteRepository(db), cohorts, new EnrollmentRepository(db), new WorkplacePeriodRepository(db), new CertificationCandidateRepository(db), offerings);
        using var content = new MemoryStream([1]);
        var targetFailure = scenario is "foreign-cohort" or "wrong-site";
        var request = new UploadDocumentCommand("QA denied", null, "Course", "Staff", targetFailure ? "None" : scenario, targetFailure ? null : Guid.NewGuid(), scenario == "wrong-site" ? site.Id : null, null, targetFailure ? cohort.Id.Value : null, "QA", "qa.pdf", "application/pdf", 1, content);
        var error = await Assert.ThrowsAsync<ForbiddenApplicationException>(() => upload.Handle(request, CancellationToken.None));
        Assert.Equal(ErrorKeys.DocumentForbidden, error.ErrorKey);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.Documents.AnyAsync(x => x.OrganizationId == organizationId));
    }

    private sealed class TestUser(Guid organizationId, Guid? studentId = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => studentId;
        public Guid? OrganizationId => organizationId;
        public string? Application => "pedagora";
        public string? Email => null;
        public string? DisplayName => "QA";
        public IReadOnlySet<string> Roles => studentId.HasValue ? new HashSet<string> { "PedagoraPilot.Student" } : new HashSet<string>();
        public IReadOnlySet<string> Permissions { get; } = new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => [];
        public bool HasContextualScopeRestrictions => false;
        public bool HasPermission(string permission) => false;
        public bool CanViewSite(Guid siteId) => true;
        public bool CanManageSite(Guid siteId) => !studentId.HasValue;
        public bool CanViewProgram(Guid siteId, Guid programId) => true;
        public bool CanManageProgram(Guid siteId, Guid programId) => !studentId.HasValue;
        public bool CanViewCohort(Guid siteId, Guid programId, Guid cohortId) => true;
        public bool CanManageCohort(Guid siteId, Guid programId, Guid cohortId) => !studentId.HasValue;
        public bool CanViewExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => true;
        public bool CanManageExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => !studentId.HasValue;
    }
}
