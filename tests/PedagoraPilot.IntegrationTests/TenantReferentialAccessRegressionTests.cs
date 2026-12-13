using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Domain.Learning;
using FluentAssertions;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Application.Catalog.Programs;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Infrastructure.Persistence.Repositories;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

/// <summary>
/// Requires the PostgreSQL test database configured by PEDAGORA_TEST_DB.
/// Verifies the same business visibility contract for the list and detail endpoints.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class TenantReferentialAccessRegressionTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Tenant_owned_referential_without_offering_is_visible_only_to_unrestricted_owner()
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "Test family", "ph-book");
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "Training", "desc", "ph-book", 120, ["skills"], organizationId: organizationId);
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "Referential");
        var version = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2026, 10, 1), 120, 0, 0, []);
        version.Publish(DateTime.UtcNow);

        db.ProgramFamilies.Add(family);
        db.TrainingPrograms.Add(program);
        db.Referentials.Add(referential);
        db.ReferentialVersions.Add(version);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var programs = new TrainingProgramRepository(db);
        var families = new ProgramFamilyRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var referentials = new ReferentialRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var owner = new TestCurrentUser(organizationId);
        var otherTenant = new TestCurrentUser(Guid.NewGuid());
        var restrictedOwner = new TestCurrentUser(organizationId, restricted: true);

        var listing = new GetReferentialsQueryHandler(referentials, versions, programs, families, offerings, sites, owner);
        var results = await listing.Handle(new GetReferentialsQuery(), CancellationToken.None);
        results.Should().ContainSingle(x => x.Id == version.Id);
        await TenantCatalogAccess.EnsureReferentialVersionAsync(owner, version.Id, versions, referentials, offerings, sites, programs, CancellationToken.None);

        var restrictedListing = new GetReferentialsQueryHandler(referentials, versions, programs, families, offerings, sites, restrictedOwner);
        (await restrictedListing.Handle(new GetReferentialsQuery(), CancellationToken.None)).Should().NotContain(x => x.Id == version.Id);
        Func<Task> restrictedRead = () => TenantCatalogAccess.EnsureReferentialVersionAsync(restrictedOwner, version.Id, versions, referentials, offerings, sites, programs, CancellationToken.None);
        await restrictedRead.Should().ThrowAsync<ForbiddenApplicationException>();

        Func<Task> crossTenantRead = () => TenantCatalogAccess.EnsureReferentialVersionAsync(otherTenant, version.Id, versions, referentials, offerings, sites, programs, CancellationToken.None);
        await crossTenantRead.Should().ThrowAsync<ForbiddenApplicationException>();
    }

    [Fact]
    public async Task Contextually_restricted_user_requires_a_matching_active_offering()
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "Test family", "ph-book");
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "Training", "desc", "ph-book", 120, ["skills"], organizationId: organizationId);
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "Referential");
        var version = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2026, 10, 1), 120, 0, 0, []);
        version.Publish(DateTime.UtcNow);
        var site = TrainingSite.Create(organizationId, $"S{Guid.NewGuid():N}"[..12], "Nice", "Nice");
        var offering = ProgramOffering.Create(site.Id, program.Id);
        db.ProgramFamilies.Add(family);
        db.TrainingPrograms.Add(program);
        db.Referentials.Add(referential);
        db.ReferentialVersions.Add(version);
        db.TrainingSites.Add(site);
        db.ProgramOfferings.Add(offering);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var programs = new TrainingProgramRepository(db);
        var families = new ProgramFamilyRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var referentials = new ReferentialRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var allowed = new TestCurrentUser(organizationId, restricted: true, siteId: site.Id, programId: program.Id);
        var wrongProgram = new TestCurrentUser(organizationId, restricted: true, siteId: site.Id, programId: Guid.NewGuid());

        await TenantCatalogAccess.EnsureReferentialVersionAsync(allowed, version.Id, versions, referentials, offerings, sites, programs, CancellationToken.None);
        Func<Task> denied = () => TenantCatalogAccess.EnsureReferentialVersionAsync(wrongProgram, version.Id, versions, referentials, offerings, sites, programs, CancellationToken.None);
        await denied.Should().ThrowAsync<ForbiddenApplicationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_or_archived_versions_reject_all_competency_mutations(bool archived)
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "Test family", "ph-book");
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "Training", "desc", "ph-book", 120, ["skills"], organizationId: organizationId);
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "Referential");
        var version = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2026, 10, 1), 120, 0, 0, []);
        var definition = CompetencyDefinition.Create(version.Id, null, "CP1", "Original", CompetencyKind.Learning, 1);
        version.Publish(DateTime.UtcNow);
        if (archived) version.Archive(new DateOnly(2027, 1, 1));
        db.AddRange(family, program, referential, version, definition);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var definitions = new CompetencyDefinitionRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var referentials = new ReferentialRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var programs = new TrainingProgramRepository(db);
        var owner = new TestCurrentUser(organizationId);
        var create = new CreateCompetencyDefinitionCommandHandler(definitions, null!, owner, versions, referentials, offerings, sites, programs);
        var update = new UpdateCompetencyDefinitionCommandHandler(definitions, null!, owner, versions, referentials, offerings, sites, programs);
        var delete = new DeleteCompetencyDefinitionCommandHandler(definitions, null!, null!, owner, versions, referentials, offerings, sites, programs);
        Func<Task> createAct = () => create.Handle(new(version.Id, null, "CP2", "New", "learning", 2, true), CancellationToken.None);
        Func<Task> updateAct = () => update.Handle(new(version.Id, definition.Id, null, "CP1", "Changed", "learning", 1, true), CancellationToken.None);
        Func<Task> deleteAct = () => delete.Handle(new(version.Id, definition.Id), CancellationToken.None);
        await createAct.Should().ThrowAsync<ConflictApplicationException>();
        await updateAct.Should().ThrowAsync<ConflictApplicationException>();
        await deleteAct.Should().ThrowAsync<ConflictApplicationException>();
        db.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publication_and_competency_edit_cannot_both_commit_from_same_revision(bool publishFirst)
    {
        await using var seed = fixture.CreateContext();
        // Seed full graph, not an orphan version.
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "Test family", "ph-book");
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "Training", "desc", "ph-book", 120, ["skills"], organizationId: Guid.NewGuid());
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "Referential");
        var version = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2026, 10, 1), 120, 0, 0, []);
        seed.AddRange(family, program, referential, version);
        await seed.SaveChangesAsync();
        await using var editDb = fixture.CreateContext();
        await using var publishDb = fixture.CreateContext();
        var editVersion = await editDb.ReferentialVersions.SingleAsync(x => x.Id == version.Id);
        var publishVersion = await publishDb.ReferentialVersions.SingleAsync(x => x.Id == version.Id);
        editVersion.RegisterCompetencyChange();
        editDb.CompetencyDefinitions.Add(CompetencyDefinition.Create(version.Id, null, "CP1", "Test", CompetencyKind.Learning, 1));
        publishVersion.Publish(DateTime.UtcNow);
        if (publishFirst)
        {
            await publishDb.SaveChangesAsync();
            Func<Task> second = () => editDb.SaveChangesAsync();
            await second.Should().ThrowAsync<DbUpdateConcurrencyException>();
        }
        else
        {
            await editDb.SaveChangesAsync();
            Func<Task> second = () => publishDb.SaveChangesAsync();
            await second.Should().ThrowAsync<DbUpdateConcurrencyException>();
        }
        await using var verify = fixture.CreateContext();
        (await verify.CompetencyDefinitions.CountAsync(x => x.ReferentialVersionId == version.Id)).Should().Be(publishFirst ? 0 : 1);
        (await verify.ReferentialVersions.SingleAsync(x => x.Id == version.Id)).Status.Should().Be(publishFirst ? ReferentialVersionStatus.Active : ReferentialVersionStatus.Draft);
    }

    [Fact]
    public async Task Dea_editor_persists_partial_drafts_rejects_stale_writes_and_guards_publication()
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var family = await db.ProgramFamilies.SingleOrDefaultAsync(x => x.Code == "EMERGENCY_MEDICAL");
        if (family is null)
        {
            family = ProgramFamily.Create("EMERGENCY_MEDICAL", "DEA fixture", "ph-book");
            db.ProgramFamilies.Add(family);
        }
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "DEA fixture", "desc", "ph-book", 801, ["skills"], organizationId: organizationId);
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "DEA fixture");
        var version = ReferentialVersion.CreateDraft(referential.Id, "1", null, new DateOnly(2027, 1, 1), 801, 0, 0, []);
        db.AddRange(program, referential, version);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var programs = new TrainingProgramRepository(db);
        var families = new ProgramFamilyRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var referentials = new ReferentialRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var structures = new DeaReferentialStructureRepository(db);
        var owner = new TestCurrentUser(organizationId);
        var save = new SaveDeaStructureDraftCommandHandler(structures, versions, referentials, offerings, sites, programs, families, owner);
        var publish = new PublishReferentialVersionCommandHandler(referentials, versions, programs, families, structures, new CompetencyDefinitionRepository(db), offerings, sites, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db));
        var read = new GetDeaStructureQueryHandler(structures, versions, referentials, offerings, sites, programs, families, owner);
        // Synthetic labels, regulatory numeric distribution. Never used as production seed.
        int[][] groups = [[1, 2, 3], [4, 5], [6, 7], [8, 9], [10, 11]];
        int[] hoursByModule = [70, 70, 35, 105, 105, 7, 21, 35, 35, 70];
        JsonElement Document(int finalStageHours, string links = "expected", string distribution = "expected") => JsonSerializer.SerializeToElement(new
        {
            totalHours = 801, instituteHours = 556, internshipHours = 245, pedagogicalFollowupHours = 3,
            competencies = Enumerable.Range(1, 11).Select(i => new { code = $"C{i}", label = $"Fixture C{i}", number = i, kind = "Professional" }),
            blocks = Enumerable.Range(1, 5).Select(i => new { code = $"B{i}", label = $"Fixture B{i}", competencyNumbers = distribution == "blocks" && i == 1 ? new[] { 1, 2, 4 }
                : distribution == "blocks" && i == 2 ? new[] { 3, 5 } : groups[i - 1] }),
            modules = Enumerable.Range(1, 10).Select(i =>
            {
                var row = new Dictionary<string, object> { ["code"] = $"M{i}", ["label"] = $"Fixture M{i}", ["number"] = i, ["hours"] = distribution == "modules" && i == 1 ? 60 : distribution == "modules" && i == 2 ? 80 : hoursByModule[i - 1] };
                if (links != "missing")
                    row["competencyNumbers"] = i == 8 ? new[] { 8, 9 } : i == 1 && links == "invalid" ? new[] { 999 }
                        : i == 1 && links == "duplicate" ? new[] { 1, 1 } : i == 1 && links == "wrong" ? new[] { 2 }
                        : new[] { i > 8 ? i + 1 : i };
                return row;
            }),
            stages = (distribution == "stages" ? new[] { 60, 80, finalStageHours } : new[] { 70, 70, finalStageHours }).Select((h, i) => new { label = $"Fixture S{i}", hours = h }),
            assessmentByBlock = Enumerable.Range(1, 5).Select(i => new { block = $"B{i}", modes = new[] { "Fixture assessment" } })
        });
        // Old saved drafts without module links must remain readable and editable.
        var first = await save.Handle(new(version.Id, Document(104, "missing"), ExpectEmpty: true), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var persisted = await read.Handle(new(version.Id), CancellationToken.None);
        persisted!.UpdatedAtUtc.Should().Be(first.UpdatedAtUtc);
        Func<Task> incomplete = () => publish.Handle(new(version.Id), CancellationToken.None);
        await incomplete.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
        db.ChangeTracker.Clear();
        Func<Task> duplicateInit = () => save.Handle(new(version.Id, Document(105), ExpectEmpty: true), CancellationToken.None);
        await duplicateInit.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_STRUCTURE_CHANGED");
        db.ChangeTracker.Clear();
        var legacy = await save.Handle(new(version.Id, Document(105, "missing"), new DateTimeOffset(persisted.UpdatedAtUtc)), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Func<Task> missingLinks = () => publish.Handle(new(version.Id), CancellationToken.None);
        await missingLinks.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
        db.ChangeTracker.Clear();
        Func<Task> invalidLinks = () => save.Handle(new(version.Id, Document(105, "invalid"), new DateTimeOffset(legacy.UpdatedAtUtc)), CancellationToken.None);
        await invalidLinks.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_STRUCTURE_COMPETENCY_REFERENCE_INVALID");
        db.ChangeTracker.Clear();
        Func<Task> duplicateLinks = () => save.Handle(new(version.Id, Document(105, "duplicate"), new DateTimeOffset(legacy.UpdatedAtUtc)), CancellationToken.None);
        await duplicateLinks.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_STRUCTURE_INVALID");
        db.ChangeTracker.Clear();
        var wrong = await save.Handle(new(version.Id, Document(105, "wrong"), new DateTimeOffset(legacy.UpdatedAtUtc)), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Func<Task> wrongLinks = () => publish.Handle(new(version.Id), CancellationToken.None);
        await wrongLinks.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
        db.ChangeTracker.Clear();
        // Each distribution error is a valid draft with correct totals but cannot be published.
        var lastSaved = wrong;
        foreach (var distribution in new[] { "modules", "stages", "blocks" })
        {
            lastSaved = await save.Handle(new(version.Id, Document(105, distribution: distribution),
                new DateTimeOffset(lastSaved.UpdatedAtUtc)), CancellationToken.None);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Func<Task> invalidDistribution = () => publish.Handle(new(version.Id), CancellationToken.None);
            await invalidDistribution.Should().ThrowAsync<ConflictApplicationException>()
                .WithMessage("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
            db.ChangeTracker.Clear();
        }
        var next = await save.Handle(new(version.Id, Document(105), new DateTimeOffset(lastSaved.UpdatedAtUtc)), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Func<Task> stale = () => save.Handle(new(version.Id, Document(104), new DateTimeOffset(first.UpdatedAtUtc)), CancellationToken.None);
        await stale.Should().ThrowAsync<ConflictApplicationException>().WithMessage("DEA_STRUCTURE_CHANGED");
        db.ChangeTracker.Clear();
        var foreign = new SaveDeaStructureDraftCommandHandler(structures, versions, referentials, offerings, sites, programs, families, new TestCurrentUser(Guid.NewGuid()));
        Func<Task> crossTenant = () => foreign.Handle(new(version.Id, Document(105)), CancellationToken.None);
        await crossTenant.Should().ThrowAsync<ForbiddenApplicationException>();
        db.ChangeTracker.Clear();
        await publish.Handle(new(version.Id), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Func<Task> published = () => save.Handle(new(version.Id, Document(104), new DateTimeOffset(next.UpdatedAtUtc)), CancellationToken.None);
        await published.Should().ThrowAsync<ConflictApplicationException>();
        db.ChangeTracker.Clear();
        var actual = await read.Handle(new(version.Id), CancellationToken.None);
        actual!.Content.GetProperty("stages").EnumerateArray().Sum(x => x.GetProperty("hours").GetInt32()).Should().Be(245);
        var savedModules = actual!.Content.GetProperty("modules").EnumerateArray().ToArray();
        savedModules.Sum(x => x.GetProperty("hours").GetInt32()).Should().Be(553);
        savedModules.Single(x => x.GetProperty("number").GetInt32() == 8)
            .GetProperty("competencyNumbers").EnumerateArray().Select(x => x.GetInt32()).Should().Equal(8, 9);
    }

    [Theory]
    [InlineData("ROAD_EDUCATION", "RNCP41862 – CCP1 + CCP2", 13)]
    [InlineData("MOTORCYCLE", "RNCP41862BC03", 4)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862 – BC04", 5)]
    [InlineData("ROAD_EDUCATION", "RNCP35329 – historique", 0)]
    public async Task Road_program_creation_persists_draft_and_correct_template(string familyCode, string reference, int expectedRows)
    {
        await using var db = fixture.CreateContext();
        var family = await db.ProgramFamilies.SingleOrDefaultAsync(x => x.Code == familyCode);
        if (family is null)
        {
            family = ProgramFamily.Create(familyCode, familyCode, "ph-book");
            db.ProgramFamilies.Add(family);
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        var owner = new TestCurrentUser(Guid.NewGuid());
        var programs = new TrainingProgramRepository(db);
        var families = new ProgramFamilyRepository(db);
        var refs = new ReferentialRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var competencies = new CompetencyDefinitionRepository(db);
        var create = new CreateProgramCommandHandler(families, programs, refs, versions, competencies, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db), new DeaReferentialStructureRepository(db));
        var dto = await create.Handle(new(familyCode, $"P{Guid.NewGuid():N}"[..12], "QA formation", "desc", reference,
            "ph-book", 120, "draft", new[] { "skills" }, null), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var referential = await db.Referentials.SingleAsync(x => x.ProgramId == dto.Id);
        var draft = await db.ReferentialVersions.SingleAsync(x => x.ReferentialId == referential.Id);
        draft.Status.Should().Be(ReferentialVersionStatus.Draft);
        var rows = await db.CompetencyDefinitions.Where(x => x.ReferentialVersionId == draft.Id).ToArrayAsync();
        rows.Should().HaveCount(expectedRows);
        if (expectedRows > 0)
            rows.Where(x => x.ParentId.HasValue).Should().OnlyContain(x => rows.Any(p => x.ParentId.HasValue && p.Id == x.ParentId.Value && !p.ParentId.HasValue));
        var publish = new PublishReferentialVersionCommandHandler(refs, versions, programs, families,
            new DeaReferentialStructureRepository(db), competencies, new ProgramOfferingRepository(db), new TrainingSiteRepository(db), owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db));
        if (expectedRows == 0)
        {
            Func<Task> act = () => publish.Handle(new(draft.Id), CancellationToken.None);
            await act.Should().ThrowAsync<ConflictApplicationException>().WithMessage(ErrorKeys.ReferentialCompetenciesRequired);
        }
        else
        {
            Func<Task> incomplete = () => publish.Handle(new(draft.Id), CancellationToken.None);
            await incomplete.Should().ThrowAsync<ConflictApplicationException>().WithMessage(familyCode == "ROAD_EDUCATION" ? "REFERENTIAL_PUBLICATION_HOURS_INCOMPLETE" : "REFERENTIAL_PUBLICATION_IDENTITY_REQUIRED");
            draft.SetRegulatoryIdentity("RNCP", null, "Fixture certifier", null, null, null, null, null, null);
            draft.SetTrainingRequirements(new ReferentialTrainingRequirements([new("V1", "Fixture hours", "classroom", 120, true)], []));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await publish.Handle(new(draft.Id), CancellationToken.None);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var active = await db.ReferentialVersions.SingleAsync(x => x.Id == draft.Id);
            active.Status.Should().Be(ReferentialVersionStatus.Active);
            var update = new UpdateProgramCommandHandler(families, programs, new ProgramOfferingRepository(db), refs, versions, competencies, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db), new DeaReferentialStructureRepository(db));
            var command = new UpdateProgramCommand(dto.Id, familyCode, "QA updated", "desc", "RNCP41862 – V-next", "ph-book", 120, "draft", new[] { "skills" });
            await update.Handle(command, CancellationToken.None);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await update.Handle(command, CancellationToken.None);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var saved = await db.ReferentialVersions.Where(x => x.ReferentialId == referential.Id).ToArrayAsync();
            saved.Should().HaveCount(2);
            saved.Should().ContainSingle(x => x.Id == active.Id && x.Status == ReferentialVersionStatus.Active);
            saved.Should().ContainSingle(x => x.VersionLabel == "V-next" && x.Status == ReferentialVersionStatus.Draft);
        }
    }

    [Fact]
    public async Task Source_free_initialization_is_org_wide_and_preserves_existing_version()
    {
        await using var db = fixture.CreateContext();
        var family = await db.ProgramFamilies.SingleOrDefaultAsync(x => x.Code == "ROAD_EDUCATION");
        if (family is null)
        {
            family = ProgramFamily.Create("ROAD_EDUCATION", "Road education", "ph-book");
            db.ProgramFamilies.Add(family);
        }
        var organizationId = Guid.NewGuid();
        var program = TrainingProgram.Create(family.Id, $"P{Guid.NewGuid():N}"[..12], "Training", "desc", "ph-book", 120, ["skills"], organizationId: organizationId);
        var referential = Referential.Create(program.Id, $"R{Guid.NewGuid():N}"[..12], "Referential");
        var old = ReferentialVersion.CreateDraft(referential.Id, "old", "RNCP41862", new DateOnly(2026, 10, 1), 120, 0, 0, []);
        old.Publish(DateTime.UtcNow);
        db.TrainingPrograms.Add(program);
        db.Referentials.Add(referential);
        db.ReferentialVersions.Add(old);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        CreateReferentialVersionCommandHandler Handler(ICurrentUser actor) => new(
            new ReferentialRepository(db), new ReferentialVersionRepository(db), new TrainingProgramRepository(db),
            new ProgramFamilyRepository(db), new DeaReferentialStructureRepository(db), actor,
            new ProgramOfferingRepository(db), new TrainingSiteRepository(db), new CompetencyDefinitionRepository(db),
            new PedagogicalTopicRepository(db), new WorkplaceActivityDefinitionRepository(db),
            new WorkplaceDocumentRequirementRepository(db), new CertificationSchemeRepository(db));
        var command = new CreateReferentialVersionCommand(referential.Id, "new", "RNCP41862", new DateOnly(2026, 12, 9), 120, 58, 0, [], null, null);
        Func<Task> restricted = () => Handler(new TestCurrentUser(organizationId, restricted: true)).Handle(command, CancellationToken.None);
        await restricted.Should().ThrowAsync<ForbiddenApplicationException>();
        Func<Task> foreign = () => Handler(new TestCurrentUser(Guid.NewGuid())).Handle(command, CancellationToken.None);
        await foreign.Should().ThrowAsync<ForbiddenApplicationException>();
        var created = await Handler(new TestCurrentUser(organizationId)).Handle(command, CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.CompetencyDefinitions.CountAsync(x => x.ReferentialVersionId == created.Id)).Should().Be(13);
        (await db.CompetencyDefinitions.CountAsync(x => x.ReferentialVersionId == old.Id)).Should().Be(0);
        (await db.ReferentialVersions.SingleAsync(x => x.Id == created.Id)).Status.Should().Be(ReferentialVersionStatus.Draft);
        (await db.ReferentialVersions.SingleAsync(x => x.Id == old.Id)).Status.Should().Be(ReferentialVersionStatus.Active);
    }

    [Fact]
    public async Task Custom_program_starts_in_draft_and_edit_preserves_published_version()
    {
        await using var db = fixture.CreateContext();
        var organizationId = Guid.NewGuid();
        var family = ProgramFamily.Create($"F{Guid.NewGuid():N}"[..12], "Custom fixture", "ph-book");
        db.ProgramFamilies.Add(family);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var owner = new TestCurrentUser(organizationId);
        var programs = new TrainingProgramRepository(db);
        var families = new ProgramFamilyRepository(db);
        var refs = new ReferentialRepository(db);
        var versions = new ReferentialVersionRepository(db);
        var competencies = new CompetencyDefinitionRepository(db);
        var offerings = new ProgramOfferingRepository(db);
        var sites = new TrainingSiteRepository(db);
        var create = new CreateProgramCommandHandler(families, programs, refs, versions, competencies, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db), new DeaReferentialStructureRepository(db));
        var dto = await create.Handle(new(family.Code, $"P{Guid.NewGuid():N}"[..12], "Custom course", "desc", "V1",
            "ph-book", 120, "draft", new[] { "skills", "planning" }, null), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rf = await db.Referentials.SingleAsync(x => x.ProgramId == dto.Id);
        var first = await db.ReferentialVersions.SingleAsync(x => x.ReferentialId == rf.Id);
        first.Status.Should().Be(ReferentialVersionStatus.Draft);
        (await db.CompetencyDefinitions.CountAsync(x => x.ReferentialVersionId == first.Id)).Should().Be(0);
        var denied = new PublishReferentialVersionCommandHandler(refs, versions, programs, families,
            new DeaReferentialStructureRepository(db), competencies, offerings, sites,
            new TestCurrentUser(organizationId, restricted: true), new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db));
        Func<Task> deniedPublish = () => denied.Handle(new(first.Id), CancellationToken.None);
        await deniedPublish.Should().ThrowAsync<ForbiddenApplicationException>();
        db.ChangeTracker.Clear();
        // Author a minimal custom curriculum before the explicit publication.
        db.CompetencyDefinitions.Add(CompetencyDefinition.Create(first.Id, null, "CUSTOM-C01", "Fixture competency", CompetencyKind.Professional, 1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var publish = new PublishReferentialVersionCommandHandler(refs, versions, programs, families,
            new DeaReferentialStructureRepository(db), competencies, offerings, sites, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db));
        await publish.Handle(new(first.Id), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var update = new UpdateProgramCommandHandler(families, programs, offerings, refs, versions, competencies, owner, new PedagogicalTopicRepository(db), new CertificationSchemeRepository(db), new DeaReferentialStructureRepository(db));
        await update.Handle(new(dto.Id, family.Code, "Custom course updated", "desc", "V2", "ph-book", 130,
            "draft", new[] { "skills" }), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rows = await db.ReferentialVersions.Where(x => x.ReferentialId == rf.Id).ToArrayAsync();
        rows.Should().HaveCount(2);
        rows.Should().ContainSingle(x => x.Id == first.Id && x.Status == ReferentialVersionStatus.Active && x.EffectiveTo == null);
        rows.Should().ContainSingle(x => x.VersionLabel == "V2" && x.Status == ReferentialVersionStatus.Draft);
        var versionCreator = new CreateReferentialVersionCommandHandler(refs, versions, programs, families,
            new DeaReferentialStructureRepository(db), owner, offerings, sites, competencies,
            new PedagogicalTopicRepository(db), new WorkplaceActivityDefinitionRepository(db),
            new WorkplaceDocumentRequirementRepository(db), new CertificationSchemeRepository(db));
        var command = new CreateReferentialVersionCommand(rf.Id, "V3", null, new DateOnly(2027, 1, 1),
            130, 0, 0, new[] { "skills" }, null, null, Publish: true);
        Func<Task> combined = () => versionCreator.Handle(command, CancellationToken.None);
        await combined.Should().ThrowAsync<ConflictApplicationException>().WithMessage(ErrorKeys.ReferentialReviewRequired);
        Func<Task> combinedClone = () => versionCreator.Handle(command with { SourceVersionId = first.Id }, CancellationToken.None);
        await combinedClone.Should().ThrowAsync<ConflictApplicationException>().WithMessage(ErrorKeys.ReferentialCloneDraftRequired);
        (await db.ReferentialVersions.CountAsync(x => x.ReferentialId == rf.Id)).Should().Be(2);
    }

    private sealed class TestCurrentUser(Guid organizationId, bool restricted = false, Guid? siteId = null, Guid? programId = null) : ICurrentUser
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
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => restricted ? [new ContextualScopeAssignment(ContextualScopeLevel.Program, siteId, programId)] : [];
        public bool HasContextualScopeRestrictions => restricted;
        public bool HasPermission(string permission) => false;
        public bool CanViewSite(Guid candidateSiteId) => !restricted || candidateSiteId == siteId;
        public bool CanManageSite(Guid candidateSiteId) => CanViewSite(candidateSiteId);
        public bool CanViewProgram(Guid candidateSiteId, Guid candidateProgramId) => !restricted || (candidateSiteId == siteId && candidateProgramId == programId);
        public bool CanManageProgram(Guid candidateSiteId, Guid candidateProgramId) => CanViewProgram(candidateSiteId, candidateProgramId);
        public bool CanViewCohort(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId) => CanViewProgram(candidateSiteId, candidateProgramId);
        public bool CanManageCohort(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId) => CanViewCohort(candidateSiteId, candidateProgramId, candidateCohortId);
        public bool CanViewExam(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId, Guid candidateExamId) => CanViewProgram(candidateSiteId, candidateProgramId);
        public bool CanManageExam(Guid candidateSiteId, Guid candidateProgramId, Guid candidateCohortId, Guid candidateExamId) => CanViewExam(candidateSiteId, candidateProgramId, candidateCohortId, candidateExamId);
    }
}
