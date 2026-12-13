using Microsoft.EntityFrameworkCore;
using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Workplace;

namespace PedagoraPilot.Application.Catalog.Referentials;

// RNCP41862 supplied sheet, 29 April 2026, pages 1, 5.
// No training/placement hours or pedagogical resources are inferred from the exam duration.
public static class HeavyVehicleTemplateInitialization
{
    public static bool Matches(string? family, string? code) =>
        string.Equals(family, "HEAVY_VEHICLE", StringComparison.OrdinalIgnoreCase) &&
        (string.Equals(code?.Trim(), "RNCP41862BC04", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(code?.Trim(), "RNCP41862", StringComparison.OrdinalIgnoreCase));

    public static void FillIdentity(ReferentialVersion v) => v.SetRegulatoryIdentity(
        v.Registry ?? "RNCP", v.QualificationLevel ?? "5", v.Certifier ?? "MINISTERE DU TRAVAIL DU PLEIN EMPLOI ET DE L' INSERTION",
        v.NsfCode ?? "311u", v.Formacode ?? "31802", v.PreviousCertificationCode ?? "RNCP35329BC04",
        v.OfficialSource ?? "https://www.francecompetences.fr/recherche/rncp/41862", v.RegulatoryFrom ?? new DateOnly(2026,4,29), v.RegulatoryTo ?? new DateOnly(2027,4,28));

    public static CertificationScheme BuildScheme(Guid id)
    {
        var scheme = CertificationScheme.Create(id, "CCS-HEAVY", "CCS Groupe lourd — Certification");
        var unit = scheme.AddUnit("RNCP41862BC04", "Formation à la conduite des véhicules du groupe lourd", 1);
        scheme.AddStep(unit.Id, "MSP", "Mise en situation professionnelle (hors circulation et en circulation)", CertificationStepKind.Practical, 120, 1);
        scheme.AddStep(unit.Id, "ET", "Entretien technique (étude de cas et prestation)", CertificationStepKind.TechnicalInterview, 60, 2);
        scheme.AddStep(null, "EF", "Entretien final", CertificationStepKind.FinalInterview, 15, 3);
        return scheme;
    }

    internal static async Task FillAsync(ReferentialVersion v, string? family, IReadOnlyCollection<string> caps,
        ICertificationSchemeRepository schemes, CancellationToken ct)
    {
        if (!Matches(family, v.CertificationCode)) return;
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        FillIdentity(v);
        if (caps.Contains("certification", StringComparer.OrdinalIgnoreCase))
        {
            var existing = await schemes.Query(false).Where(x => x.ReferentialVersionId == v.Id).Select(x => x.Code).ToArrayAsync(ct);
            if (!existing.Contains("CCS-HEAVY", StringComparer.OrdinalIgnoreCase))
                await schemes.AddAsync(BuildScheme(v.Id), ct);
        }
    }
}

public sealed record ApplyHeavyVehicleTemplateCommand(Guid VersionId, long ExpectedRevision) : ICommand<RegulatoryIdentityResult>, ISerializableTransactionalRequest;
public sealed class ApplyHeavyVehicleTemplateCommandHandler(ICurrentUser current, IReferentialVersionRepository versions,
    IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites,
    ITrainingProgramRepository programs, IProgramFamilyRepository families, ICertificationSchemeRepository schemes) : IRequestHandler<ApplyHeavyVehicleTemplateCommand, RegulatoryIdentityResult>
{
    public async Task<RegulatoryIdentityResult> Handle(ApplyHeavyVehicleTemplateCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var program = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        var family = await families.GetByIdAsync(program.FamilyId, false, ct);
        if (!HeavyVehicleTemplateInitialization.Matches(family?.Code, v.CertificationCode))
            throw new ConflictApplicationException("REFERENTIAL_TEMPLATE_HEAVY_VEHICLE_ONLY");
        var caps = (await versions.GetCapabilitiesAsync(new[] { v.Id }, ct)).GetValueOrDefault(v.Id, Array.Empty<string>());
        await HeavyVehicleTemplateInitialization.FillAsync(v, family?.Code, caps, schemes, ct);
        return RegulatoryIdentityAccess.Project(v);
    }
}
