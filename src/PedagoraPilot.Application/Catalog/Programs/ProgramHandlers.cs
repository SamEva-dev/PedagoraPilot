using PedagoraPilot.Application.Abstractions.Security;
using DomainRelay.Abstractions;
using PedagoraPilot.Domain.Training;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Application.Catalog.Referentials;

namespace PedagoraPilot.Application.Catalog.Programs;
public sealed class CreateProgramCommandHandler(
    IProgramFamilyRepository families,
    ITrainingProgramRepository programs,
    IReferentialRepository referentials,
    IReferentialVersionRepository versions,
    ICompetencyDefinitionRepository competencies,
    ICurrentUser current, IPedagogicalTopicRepository topics, ICertificationSchemeRepository schemes, IDeaReferentialStructureRepository structures) : IRequestHandler<CreateProgramCommand, TrainingProgramDto>
{
    public async Task<TrainingProgramDto> Handle(CreateProgramCommand r, CancellationToken ct)
    {
        var organizationId = TenantScope.Organization(current);
        var family = await families.GetByCodeAsync(r.FamilyCode, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramFamilyNotFound);
        if (await programs.CodeExistsAsync(organizationId, r.Code, null, ct))
            throw new ConflictApplicationException(ErrorKeys.ProgramCodeAlreadyExists);

        var p = TrainingProgram.Create(family.Id, r.Code, r.Name, r.DescriptionKey, r.Icon, r.DurationHours, r.EnabledModules, r.ExternalKey, organizationId);
        await programs.AddAsync(p, ct);

        // A tenant-created formation must own its referential immediately.
        // Publication is a separate, explicitly authorized step for every family.
        var referential = Referential.Create(p.Id, p.Code.Value, p.Name);
        await referentials.AddAsync(referential, ct);
        var (versionLabel, certificationCode) = ReferentialVersionText.Parse(r.ReferenceVersion);
        var version = ReferentialVersion.CreateDraft(
            referential.Id,
            versionLabel,
            certificationCode,
            DateOnly.FromDateTime(DateTime.UtcNow),
            p.DurationHours,
            0,
            0,
            p.Capabilities);
        // A recognised road certification gets a populated draft. Unknown curricula
        // stay in draft for manual authoring and explicit publication.
        await RoadReferentialInitialization.SeedNewDraftAsync(version, family.Code, competencies, ct);
        await EcsrTemplateInitialization.FillAsync(version, family.Code, version.Capabilities, topics, schemes, ct);
        await MotorcycleTemplateInitialization.FillAsync(version, family.Code, version.Capabilities, schemes, ct);
        await HeavyVehicleTemplateInitialization.FillAsync(version, family.Code, version.Capabilities, schemes, ct);
        await DeaTemplateInitialization.FillAsync(version, family.Code, p.OrganizationId, structures, ct);
        await versions.AddAsync(version, ct);

        return ProgramDtoFactory.Create(p, family.Code, [], ReferentialVersionText.Display(version))
            with { CanViewWithoutOffering = organizationId.HasValue && !current.HasContextualScopeRestrictions };
    }
}

public sealed class UpdateProgramCommandHandler(
    IProgramFamilyRepository families,
    ITrainingProgramRepository programs,
    IProgramOfferingRepository offerings,
    IReferentialRepository referentials,
    IReferentialVersionRepository versions,
    ICompetencyDefinitionRepository competencies,
    ICurrentUser current, IPedagogicalTopicRepository topics, ICertificationSchemeRepository schemes, IDeaReferentialStructureRepository structures) : IRequestHandler<UpdateProgramCommand, TrainingProgramDto>
{
    public async Task<TrainingProgramDto> Handle(UpdateProgramCommand r, CancellationToken ct)
    {
        var p = await programs.GetByIdAsync(r.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        if (p.OrganizationId.HasValue)
            TenantScope.Ensure(current, p.OrganizationId.Value);
        else
            TenantScope.RequirePlatform(current);
        var family = await families.GetByCodeAsync(r.FamilyCode, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramFamilyNotFound);
        p.Update(family.Id, r.Name, r.DescriptionKey, r.Icon, r.DurationHours, p.Status, r.EnabledModules);

        var referential = await referentials.Query(false).FirstOrDefaultAsync(x => x.ProgramId == p.Id, ct);
        string? displayVersion = null;
        if (referential is not null)
        {
            var existing = await versions.Query(true)
                .Where(x => x.ReferentialId == referential.Id)
                .OrderByDescending(x => x.EffectiveFrom).ToListAsync(ct);
            var active = existing.FirstOrDefault(x => x.Status == ReferentialVersionStatus.Active);
            var (versionLabel, certificationCode) = ReferentialVersionText.Parse(r.ReferenceVersion);
            var selected = existing.FirstOrDefault(x =>
                string.Equals(ReferentialVersionText.Display(x), r.ReferenceVersion?.Trim(), StringComparison.OrdinalIgnoreCase)
                || ReferentialVersionText.Equals(x, versionLabel, certificationCode));
            displayVersion = active is null ? null : ReferentialVersionText.Display(active);
            if (selected is not null)
            {
                // Repeated edits of the same draft must not create another version.
                displayVersion ??= ReferentialVersionText.Display(selected);
            }
            else
            {
                if (existing.Any(x => string.Equals(x.VersionLabel, versionLabel, StringComparison.OrdinalIgnoreCase)))
                    throw new ConflictApplicationException(ErrorKeys.ReferentialVersionAlreadyExists);
                var next = ReferentialVersion.CreateDraft(referential.Id, versionLabel, certificationCode,
                    DateOnly.FromDateTime(DateTime.UtcNow), p.DurationHours, 0, 0, p.Capabilities);
                // Keep the previous published version intact until explicit publication.
                await RoadReferentialInitialization.SeedNewDraftAsync(next, family.Code, competencies, ct);
                await EcsrTemplateInitialization.FillAsync(next, family.Code, next.Capabilities, topics, schemes, ct);
                await MotorcycleTemplateInitialization.FillAsync(next, family.Code, next.Capabilities, schemes, ct);
                await HeavyVehicleTemplateInitialization.FillAsync(next, family.Code, next.Capabilities, schemes, ct);
                await DeaTemplateInitialization.FillAsync(next, family.Code, p.OrganizationId, structures, ct);
                await versions.AddAsync(next, ct);
                displayVersion ??= ReferentialVersionText.Display(next);
            }
        }

        var sites = await offerings.Query(false).Where(x => x.ProgramId == p.Id && x.IsActive).Select(x => x.ExternalKey ?? x.SiteId.ToString()).ToListAsync(ct);
        return ProgramDtoFactory.Create(p, family.Code, sites, displayVersion ?? r.ReferenceVersion);
    }
}

public sealed class SetProgramOfferingCommandHandler(ITrainingProgramRepository programs, ITrainingSiteRepository sites, IProgramOfferingRepository offerings, ICohortRepository cohorts, ICurrentUser current) : IRequestHandler<SetProgramOfferingCommand, ProgramOfferingDto>
{
    public async Task<ProgramOfferingDto> Handle(SetProgramOfferingCommand r, CancellationToken ct)
    {
        var p = await programs.GetByIdAsync(r.ProgramId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);
        var s = await sites.GetByIdAsync(r.SiteId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SiteNotFound);
        TenantScope.Ensure(current, s.OrganizationId);
        if (p.OrganizationId.HasValue && p.OrganizationId.Value != s.OrganizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        ContextualScope.EnsureCanManageProgram(current, s.Id, p.Id);
        var x = await offerings.GetAsync(r.SiteId, r.ProgramId, true, ct);
        if (x is null)
        {
            if (!r.Active)
                throw new NotFoundApplicationException(ErrorKeys.ProgramOfferingNotFound);
            x = ProgramOffering.Create(r.SiteId, r.ProgramId, $"off-{s.Code.Value.ToLowerInvariant()}-{p.Code.Value.ToLowerInvariant()}");
            await offerings.AddAsync(x, ct);
        }

        if (!r.Active && await cohorts.Query(false).AnyAsync(c => c.ProgramOfferingId == x.Id
            && c.Status != CohortStatus.Completed && c.Status != CohortStatus.Cancelled, ct))
            throw new ConflictApplicationException(ErrorKeys.ProgramOfferingActiveCohorts);
        x.SetActive(r.Active);
        return new ProgramOfferingDto(x.Id, x.ExternalKey ?? x.Id.ToString(), x.SiteId, s.ExternalKey ?? x.SiteId.ToString(), x.ProgramId, p.ExternalKey ?? x.ProgramId.ToString(), x.IsActive);
    }
}

internal static class ReferentialVersionText
{
    public static (string VersionLabel, string? CertificationCode) Parse(string value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0) return ("1", null);
        var normalized = text.Replace('·', '-').Replace('–', '-').Replace('—', '-');
        var parts = normalized.Split('-', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].StartsWith("RNCP", StringComparison.OrdinalIgnoreCase))
            return (parts[1], parts[0].ToUpperInvariant());
        return (text, text.StartsWith("RNCP", StringComparison.OrdinalIgnoreCase) ? text.ToUpperInvariant() : null);
    }

    public static string Display(ReferentialVersion version) =>
        string.IsNullOrWhiteSpace(version.CertificationCode)
            ? version.VersionLabel
            : $"{version.CertificationCode} · {version.VersionLabel}";

    public static bool Equals(ReferentialVersion current, string versionLabel, string? certificationCode) =>
        string.Equals(current.VersionLabel, versionLabel, StringComparison.OrdinalIgnoreCase)
        && string.Equals(current.CertificationCode ?? string.Empty, certificationCode ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}

internal static class ProgramDtoFactory
{
    public static TrainingProgramDto Create(TrainingProgram p, string familyCode, IReadOnlyCollection<string> siteKeys, string? refVersion, IReadOnlyCollection<string>? capabilities = null) => new(p.Id, p.ExternalKey ?? p.Id.ToString(), p.Code.Value, p.Name, familyCode, LegacyCategory(familyCode), p.Icon, p.DescriptionKey, p.DurationHours, p.Status.ToString().ToLowerInvariant(), capabilities ?? p.Capabilities, siteKeys, refVersion, p.ResponsibleTrainerAuthGateUserId, p.ResponsibleTrainerDisplayName);
    private static string LegacyCategory(string familyCode) => familyCode.ToUpperInvariant() switch
    {
        "ROAD_EDUCATION" => "teacher",
        "MOTORCYCLE" => "motorcycle",
        "HEAVY_VEHICLE" => "heavy-vehicle",
        "PASSENGER_TRANSPORT" => "passenger-transport",
        _ => familyCode.ToLowerInvariant().Replace('_', '-')};
}
