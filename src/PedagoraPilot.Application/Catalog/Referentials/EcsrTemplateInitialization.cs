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

// Snapshot of RNCP41862 supplied by the organization (29/04/2026, pp. 1–4, 6, 9).
// Placement duration is a configurable starting value from the supplied 2021 RE.
// No regulatory claim is made for the program's total hours or the 20-minute topic default.
public static class EcsrTemplateInitialization
{
    public static bool Matches(string? family, string? code) =>
        string.Equals(family, "ROAD_EDUCATION", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(code?.Trim(), "RNCP41862", StringComparison.OrdinalIgnoreCase);

    public static void FillIdentity(ReferentialVersion v) => v.SetRegulatoryIdentity(
        v.Registry ?? "RNCP", v.QualificationLevel ?? "5", v.Certifier ?? "MINISTERE DU TRAVAIL DU PLEIN EMPLOI ET DE L' INSERTION",
        v.NsfCode ?? "311u", v.Formacode ?? "31802", v.PreviousCertificationCode ?? "RNCP35329",
        v.OfficialSource ?? "https://www.francecompetences.fr/recherche/rncp/41862", v.RegulatoryFrom ?? new DateOnly(2026,4,29), v.RegulatoryTo ?? new DateOnly(2027,4,28));

    public static IReadOnlyCollection<CertificationScheme> BuildSchemes(Guid id)
    {
        var full = CertificationScheme.Create(id, "ECSR-TITLE", "TP ECSR — Titre complet");
        var c1 = full.AddUnit("RNCP41862BC01", "Formation des apprenants conducteurs", 1);
        var c2 = full.AddUnit("RNCP41862BC02", "Sensibilisation des usagers de la route", 2);
        full.AddStep(c1.Id, "MSP", "Mise en situation professionnelle", CertificationStepKind.Practical, 120, 1);
        full.AddStep(c1.Id, "ET", "Entretien technique", CertificationStepKind.TechnicalInterview, 60, 2);
        full.AddStep(c1.Id, "QP", "Questionnaire professionnel (50 questions)", CertificationStepKind.ProfessionalQuestionnaire, 45, 3);
        full.AddStep(c2.Id, "PROD", "Questionnement à partir de productions", CertificationStepKind.ProductionQuestioning, 60, 4);
        full.AddStep(null, "EF", "Entretien final (dont dossier professionnel)", CertificationStepKind.FinalInterview, 30, 5);
        var first = CertificationScheme.Create(id, "ECSR-CCP1", "TP ECSR — CCP1 seul");
        var u1 = first.AddUnit("RNCP41862BC01", c1.Title, 1);
        foreach (var step in full.Steps.Where(x => x.UnitId == c1.Id))
            first.AddStep(u1.Id, step.Code, step.Title, step.Kind, step.DurationMinutes, step.SortOrder);
        var second = CertificationScheme.Create(id, "ECSR-CCP2", "TP ECSR — CCP2 seul");
        var u2 = second.AddUnit("RNCP41862BC02", c2.Title, 1);
        second.AddStep(u2.Id, "PRES", "Présentation d'un projet réalisé en amont de la session", CertificationStepKind.Presentation, 30, 1);
        second.AddStep(u2.Id, "ET", "Entretien technique", CertificationStepKind.TechnicalInterview, 30, 2);
        second.AddStep(u2.Id, "PROD", "Questionnement à partir de productions", CertificationStepKind.ProductionQuestioning, 30, 3);
        return [full, first, second];
    }

    public static ReferentialTrainingRequirements BuildPlacementDefaults() => new(
        [new("STAGE", "Périodes en entreprise", "internship", 280, true)],
        [new("STAGE-01", "Formation des apprenants conducteurs", 140, true, "Mettre en œuvre les compétences du CCP1."),
         new("STAGE-02", "Sensibilisation des usagers de la route", 140, true, "Mettre en œuvre les compétences du CCP2.")]);

    internal static async Task FillAsync(ReferentialVersion v, string? family, IReadOnlyCollection<string> caps,
        IPedagogicalTopicRepository topics, ICertificationSchemeRepository schemes, CancellationToken ct)
    {
        if (!Matches(family, v.CertificationCode)) return;
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        FillIdentity(v);
        if (caps.Contains("internships", StringComparer.OrdinalIgnoreCase) && v.TotalHours >= 280 && v.TrainingRequirementsJson is null)
            v.SetTrainingRequirements(BuildPlacementDefaults());
        if (caps.Contains("sheets", StringComparer.OrdinalIgnoreCase))
        {
            var existing = await topics.Query(false).Where(x => x.ReferentialVersionId == v.Id).ToArrayAsync(ct);
            foreach (var topic in ImportTpEcsr58TopicsCommandHandler.BuildCatalog(v.Id).Where(x => !existing.Any(e => e.Code == x.Code || e.Number == x.Number)))
                await topics.AddAsync(topic, ct);
        }
        if (caps.Contains("certification", StringComparer.OrdinalIgnoreCase))
        {
            var existing = await schemes.Query(false).Where(x => x.ReferentialVersionId == v.Id).Select(x => x.Code).ToArrayAsync(ct);
            // Never replace an existing scheme, even if it is incomplete or customized.
            foreach (var scheme in BuildSchemes(v.Id).Where(x => !existing.Contains(x.Code, StringComparer.OrdinalIgnoreCase)))
                await schemes.AddAsync(scheme, ct);
        }
    }
}

public sealed record ApplyEcsrTemplateCommand(Guid VersionId, long ExpectedRevision) : ICommand<RegulatoryIdentityResult>;
public sealed class ApplyEcsrTemplateCommandHandler(ICurrentUser current, IReferentialVersionRepository versions,
    IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites,
    ITrainingProgramRepository programs, IProgramFamilyRepository families, IPedagogicalTopicRepository topics,
    ICertificationSchemeRepository schemes) : IRequestHandler<ApplyEcsrTemplateCommand, RegulatoryIdentityResult>
{
    public async Task<RegulatoryIdentityResult> Handle(ApplyEcsrTemplateCommand r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        if (v.Version != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var program = await ReferentialModulesAccess.Program(v, refs, programs, ct);
        var family = await families.GetByIdAsync(program.FamilyId, false, ct);
        if (!EcsrTemplateInitialization.Matches(family?.Code, v.CertificationCode))
            throw new ConflictApplicationException("REFERENTIAL_LIBRARY_ECSR_ONLY");
        var caps = (await versions.GetCapabilitiesAsync(new[] { v.Id }, ct)).GetValueOrDefault(v.Id, Array.Empty<string>());
        await EcsrTemplateInitialization.FillAsync(v, family?.Code, caps, topics, schemes, ct);
        return RegulatoryIdentityAccess.Project(v);
    }
}
