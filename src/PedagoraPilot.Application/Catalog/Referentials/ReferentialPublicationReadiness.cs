using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Learning;

namespace PedagoraPilot.Application.Catalog.Referentials;

// Readiness is evaluated from persisted, version-scoped content, never client counters.
// DEA retains its authoritative specialist structure and guard.
public static class ReferentialPublicationReadiness
{
    public static IReadOnlyCollection<string> Evaluate(ReferentialVersion version, string? family,
        IReadOnlyCollection<string> capabilities, IReadOnlyCollection<CompetencyDefinition> definitions,
        int topicCount, bool publishedScheme)
    {
        var errors = new List<string>();
        if (string.Equals(family, "EMERGENCY_MEDICAL", StringComparison.OrdinalIgnoreCase)) return errors;
        bool Has(string code) => capabilities.Contains(code, StringComparer.OrdinalIgnoreCase);
        var road = RoadReferentialInitialization.RequiresReview(family);
        var active = definitions.Where(x => x.Active && x.ReferentialVersionId == version.Id).ToArray();
        if (capabilities.Count == 0) errors.Add("REFERENTIAL_PUBLICATION_MODULES_REQUIRED");
        if ((road || Has("skills")) && active.Length == 0) errors.Add(ErrorKeys.ReferentialCompetenciesRequired);
        var expected = RoadReferentialInitialization.Build(version.Id, family, version.CertificationCode);
        if (expected.Count > 0 && active.Length > 0 && expected.Any(e => !active.Any(a => a.Code == e.Code &&
            (e.ParentId.HasValue ? a.ParentId.HasValue && active.Any(p => p.Id == a.ParentId.Value && p.Code == expected.Single(x => x.Id == e.ParentId.Value).Code) : !a.ParentId.HasValue))))
            errors.Add("REFERENTIAL_PUBLICATION_BLOCKS_INCOMPLETE");
        if (road && (string.IsNullOrWhiteSpace(version.CertificationCode) || string.IsNullOrWhiteSpace(version.Registry) || string.IsNullOrWhiteSpace(version.Certifier)))
            errors.Add("REFERENTIAL_PUBLICATION_IDENTITY_REQUIRED");
        var requirements = version.GetTrainingRequirements();
        if ((road || requirements.Volumes.Length > 0) && requirements.Volumes.Sum(x => (long)x.Hours) != version.TotalHours)
            errors.Add("REFERENTIAL_PUBLICATION_HOURS_INCOMPLETE");
        if (Has("internships") && !requirements.Placements.Any(x => x.Mandatory))
            errors.Add("REFERENTIAL_PUBLICATION_STAGES_REQUIRED");
        if (Has("internships") && requirements.Volumes.Where(x => x.Category == "internship").Sum(x => (long)x.Hours) < requirements.Placements.Where(x => x.Mandatory).Sum(x => (long)x.Hours))
            errors.Add("REFERENTIAL_PUBLICATION_STAGE_HOURS_INCOMPLETE");
        if (Has("sheets") && topicCount == 0) errors.Add("REFERENTIAL_PUBLICATION_RESOURCES_REQUIRED");
        if (Has("certification") && !publishedScheme) errors.Add("REFERENTIAL_PUBLICATION_SCHEME_REQUIRED");
        return errors;
    }

    internal static async Task<IReadOnlyCollection<string>> ReadAsync(ReferentialVersion version, TrainingProgram program,
        IProgramFamilyRepository families, IDeaReferentialStructureRepository structures,
        IReferentialVersionRepository versions, ICompetencyDefinitionRepository competencies,
        IPedagogicalTopicRepository topics, ICertificationSchemeRepository schemes, CancellationToken ct)
    {
        var family = await families.GetByIdAsync(program.FamilyId, false, ct);
        if (string.Equals(family?.Code, "EMERGENCY_MEDICAL", StringComparison.OrdinalIgnoreCase))
        {
            try { await DeaReferentialPublicationGuard.EnsureCanPublishAsync(program, version.Id, families, structures, ct); }
            catch (ConflictApplicationException) { return ["DEA_REFERENTIAL_STRUCTURE_INCOMPLETE"]; }
            return [];
        }
        var caps = (await versions.GetCapabilitiesAsync(new[] { version.Id }, ct)).GetValueOrDefault(version.Id, Array.Empty<string>());
        var definitions = await competencies.Query(false).Where(x => x.ReferentialVersionId == version.Id && x.Active).ToArrayAsync(ct);
        var count = await topics.Query(false).CountAsync(x => x.ReferentialVersionId == version.Id && x.Active, ct);
        var scheme = await schemes.Query(false).Include(x => x.Units).Include(x => x.Steps)
            .Where(x => x.ReferentialVersionId == version.Id && x.Status == CertificationSchemeStatus.Published).ToArrayAsync(ct);
        return Evaluate(version, family?.Code, caps, definitions, count, scheme.Any(x => x.Units.Count > 0 && x.Steps.Count > 0));
    }
}
