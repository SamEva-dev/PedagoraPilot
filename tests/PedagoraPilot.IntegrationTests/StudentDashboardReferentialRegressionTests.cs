using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

// The PostgreSQL fixture recreates the database. Never run on staging or production.
[Collection(PostgresCollection.Name)]
public sealed class StudentDashboardReferentialRegressionTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Dashboard_uses_cohort_pinned_version_even_when_a_newer_version_exists(bool hasOldCompetencies, bool evaluated)
    {
        await using var db = fixture.CreateContext();
        string Code(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..12];
        var org = Organization.Provision(Guid.NewGuid(), Code("O"), "Progress QA", "FR", $"{Code("e")}@example.test", null);
        var site = TrainingSite.Create(org.Id, Code("S"), "QA site", "Nice");
        var family = ProgramFamily.Create(Code("F"), "QA family", "ph-book");
        var program = TrainingProgram.Create(family.Id, Code("P"), "QA training", "desc", "ph-book", 120, [], organizationId: org.Id);
        var offering = ProgramOffering.Create(site.Id, program.Id);
        var referential = Referential.Create(program.Id, Code("R"), "QA referential");
        var old = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2026, 1, 1), 120, 0, 0, []);
        var newer = ReferentialVersion.CreateDraft(referential.Id, "2", null, new DateOnly(2026, 9, 1), 150, 0, 0, []);
        old.Publish(DateTime.UtcNow);
        old.Archive(new DateOnly(2026, 8, 31));
        newer.Publish(DateTime.UtcNow);
        var cohort = Cohort.Create(org.Id, site.Id, offering.Id, old.Id, Code("C"), "Pinned QA cohort", new DateOnly(2026, 2, 1), new DateOnly(2026, 8, 31), 10, Guid.NewGuid(), "QA manager");
        var person = Person.Create("QA", "Learner", $"{Code("e")}@example.test", null, null);
        var identity = Guid.NewGuid();
        var learner = LearnerProfile.Create(person.Id, identity);
        var enrollment = Enrollment.Create(org.Id, learner.Id, cohort.Id, new DateOnly(2026, 2, 1));
        var newCompetency = CompetencyDefinition.Create(newer.Id, null, "NEW-CP", "New version only", CompetencyKind.Learning, 1);
        db.AddRange(org, site, family, program, offering, referential, old, newer, cohort, person, learner, enrollment, newCompetency);
        if (hasOldCompetencies)
        {
            var root = CompetencyDefinition.Create(old.Id, null, "OLD-CP", "Old version root", CompetencyKind.Learning, 1);
            var first = CompetencyDefinition.Create(old.Id, root.Id, "OLD-1", "First criterion", CompetencyKind.Learning, 2);
            var second = CompetencyDefinition.Create(old.Id, root.Id, "OLD-2", "Second criterion", CompetencyKind.Learning, 3);
            db.AddRange(root, first, second);
            if (evaluated)
            {
                var record = LearnerCompetencyRecord.Create(org.Id, enrollment.Id, first.Id);
                record.Evaluate(CompetencyLevel.Acquired, null, null, Guid.NewGuid(), "QA evaluator", DateTimeOffset.UtcNow);
                db.LearnerCompetencyRecords.Add(record);
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var repository = new ReportingReadRepository(db);
        var row = Assert.Single(await repository.GetCohortLearnerDashboardsAsync(cohort.Id.Value, org.Id));
        Assert.Equal(enrollment.Id.Value, row.EnrollmentId);
        Assert.Equal(120 * 60, row.PlannedMinutes);
        Assert.DoesNotContain("NEW-CP", row.Competencies.Keys);
        if (!hasOldCompetencies)
        {
            Assert.Empty(row.Competencies);
            Assert.Equal(0m, row.AverageCompetencyProgress);
        }
        else
        {
            var expected = evaluated ? 50m : 0m;
            Assert.Single(row.Competencies);
            Assert.Equal(expected, row.Competencies["OLD-CP"]);
            Assert.Equal(expected, row.AverageCompetencyProgress);
        }
        Assert.Empty(await repository.GetCohortLearnerDashboardsAsync(cohort.Id.Value, Guid.NewGuid()));
        Assert.Empty(db.ChangeTracker.Entries());
    }
}
