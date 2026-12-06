using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class OrganizationDashboardRegressionTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Dashboard_counts_active_catalog_programs_once_and_active_trainer_identities()
    {
        await using var db = fixture.CreateContext();
        string Code(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..12];
        var org = Organization.Provision(Guid.NewGuid(), Code("O"), "Dashboard QA", "FR", "qa@example.test", null);
        var other = Organization.Provision(Guid.NewGuid(), Code("O"), "Other QA", "FR", "other@example.test", null);
        var family = ProgramFamily.Create(Code("F"), "Test family", "ph-book");
        var siteA = TrainingSite.Create(org.Id, Code("S"), "Site A", "Nice");
        var siteB = TrainingSite.Create(org.Id, Code("S"), "Site B", "Nice");
        TrainingProgram Program(Guid? owner, ProgramStatus status)
        {
            var p = TrainingProgram.Create(family.Id, Code("P"), "Training", "desc", "ph-book", 120,
                ["planning"], organizationId: owner, responsibleTrainerAuthGateUserId: Guid.NewGuid());
            if (status != ProgramStatus.Draft) p.ChangeStatus(status);
            return p;
        }
        var draft = Program(org.Id, ProgramStatus.Draft);
        var inactive = Program(org.Id, ProgramStatus.Inactive);
        var active = Program(org.Id, ProgramStatus.Active);
        var unoffered = Program(org.Id, ProgramStatus.Active);
        var shared = Program(null, ProgramStatus.Active);
        var sharedUnoffered = Program(null, ProgramStatus.Active);
        var foreign = Program(other.Id, ProgramStatus.Active);
        db.Organizations.AddRange(org, other);
        db.ProgramFamilies.Add(family);
        db.TrainingSites.AddRange(siteA, siteB);
        db.TrainingPrograms.AddRange(draft, inactive, active, unoffered, shared, sharedUnoffered, foreign);
        db.ProgramOfferings.AddRange(ProgramOffering.Create(siteA.Id, draft.Id),
            ProgramOffering.Create(siteA.Id, inactive.Id), ProgramOffering.Create(siteA.Id, active.Id),
            ProgramOffering.Create(siteB.Id, active.Id), ProgramOffering.Create(siteA.Id, shared.Id));
        var disabledOffering = ProgramOffering.Create(siteA.Id, sharedUnoffered.Id);
        disabledOffering.SetActive(false);
        db.ProgramOfferings.Add(disabledOffering);
        var first = OrganizationMember.Create(org.Id, Guid.NewGuid(), "a@example.test", "Same", "Name");
        var second = OrganizationMember.Create(org.Id, Guid.NewGuid(), "b@example.test", "Same", "Name");
        var disabled = OrganizationMember.Create(org.Id, Guid.NewGuid(), "c@example.test", "Disabled", "Name");
        var foreignMember = OrganizationMember.Create(other.Id, Guid.NewGuid(), "d@example.test", "Foreign", "Name");
        disabled.SynchronizeIdentity(disabled.Email, disabled.FirstName, disabled.LastName, false);
        db.OrganizationMembers.AddRange(first, second, disabled, foreignMember);
        db.TrainerProfiles.AddRange(new TrainerProfile(Guid.NewGuid(), first.Id, org.Id),
            new TrainerProfile(Guid.NewGuid(), second.Id, org.Id), new TrainerProfile(Guid.NewGuid(), disabled.Id, org.Id),
            new TrainerProfile(Guid.NewGuid(), foreignMember.Id, other.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var report = await new ReportingReadRepository(db).GetOrganizationDashboardAsync(org.Id);
        Assert.NotNull(report);
        Assert.Equal(3, report.ActivePrograms);
        Assert.Equal(2, report.ActiveTrainers);
        Assert.Equal(2, report.Sites);
        Assert.Equal(0, report.ActiveCohorts);
        Assert.Equal(0, report.CertificationDecisionCount);
        Assert.Empty(db.ChangeTracker.Entries());
    }
}
