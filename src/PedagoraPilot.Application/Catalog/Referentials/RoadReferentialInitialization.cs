using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Learning;

namespace PedagoraPilot.Application.Catalog.Referentials;

// Snapshot of the supplied France compétences RNCP41862 sheet (29 April 2026, pp. 4–5).
// Codes of individual competencies are local application identifiers, not official RNCP codes.
// A family alone does not identify a certification. Never seed an unknown RNCP or a different family.
public static class RoadReferentialInitialization
{
    private sealed record Block(string Family, string Number, string Title, string[] Competencies);
    private static readonly Block[] Blocks =
    [
        new("ROAD_EDUCATION", "01", "Former des apprenants conducteurs par des actions individuelles et collectives, dans le respect des cadres réglementaires en vigueur",
        [
            "Construire et préparer le scénario d’une séance individuelle ou collective de formation",
            "Animer une séance collective de formation à la sécurité routière",
            "Animer une séance individuelle ou collective de formation à la conduite d’un véhicule léger",
            "Évaluer le degré d’acquisition des compétences des apprenants",
            "Encadrer et faciliter l’intervention d’un tiers dans une situation d’apprentissage",
            "Repérer les difficultés d’apprentissage et essayer d’y remédier",
            "Apprécier la dynamique de l’environnement routier et en identifier les risques potentiels",
        ]),
        new("ROAD_EDUCATION", "02", "Sensibiliser l’ensemble des usagers de la route à l’adoption de comportements sûrs et respectueux de l’environnement",
        [
            "Analyser une demande relative à une prestation de sensibilisation",
            "Construire et préparer une action de sensibilisation",
            "Animer une séance de sensibilisation à la sécurité routière, au respect des usagers et de l’environnement",
            "Analyser ses pratiques professionnelles afin de les faire évoluer",
        ]),
        new("MOTORCYCLE", "03", "Animer des actions de formation à la conduite en sécurité des véhicules motorisés à deux roues en circulation et hors circulation (CCS)",
        [
            "Animer une séance individuelle ou collective de formation à la conduite d’un véhicule motorisé à deux roues hors circulation",
            "Animer une séance individuelle ou collective de formation à la conduite d’un véhicule motorisé à deux roues en circulation",
            "Enseigner les spécificités de l’environnement de la circulation et de la conduite des véhicules motorisés à deux roues",
        ]),
        new("HEAVY_VEHICLE", "04", "Animer des actions de formation à la conduite en sécurité des véhicules du groupe lourd en circulation et hors circulation (CCS)",
        [
            "Conduire et manœuvrer un véhicule du groupe lourd dans le respect de la sécurité routière et des règles de circulation",
            "Animer une séance individuelle ou collective de formation à la conduite d’un véhicule du groupe lourd hors circulation",
            "Animer une séance individuelle ou collective de formation à la conduite d’un véhicule du groupe lourd en circulation",
            "Enseigner les spécificités liées à la conduite des véhicules du groupe lourd et à leur contexte d’utilisation",
        ]),
    ];

    public static bool RequiresReview(string? familyCode) =>
        Blocks.Any(x => string.Equals(x.Family, familyCode, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyCollection<CompetencyDefinition> Build(Guid versionId, string? familyCode, string? certificationCode)
    {
        var certification = certificationCode?.Trim().ToUpperInvariant();
        // Exact certification or exact complementary block, never infer from a free-text label.
        var result = new List<CompetencyDefinition>();
        foreach (var block in Blocks.Where(x => string.Equals(x.Family, familyCode, StringComparison.OrdinalIgnoreCase)))
        {
            var blockCode = $"RNCP41862BC{block.Number}";
            if (certification != "RNCP41862" &&
                !(block.Family != "ROAD_EDUCATION" && certification == blockCode)) continue;
            var parent = CompetencyDefinition.Create(versionId, null, blockCode, block.Title,
                CompetencyKind.Professional, result.Count + 1);
            result.Add(parent);
            for (var i = 0; i < block.Competencies.Length; i++)
                result.Add(CompetencyDefinition.Create(versionId, parent.Id, $"BC{block.Number}-C{i + 1:D2}",
                    block.Competencies[i], CompetencyKind.Professional, result.Count + 1));
        }
        return result;
    }

    internal static async Task SeedNewDraftAsync(ReferentialVersion version, string? familyCode,
        ICompetencyDefinitionRepository competencies, CancellationToken ct)
    {
        foreach (var definition in Build(version.Id, familyCode, version.CertificationCode))
            await competencies.AddAsync(definition, ct);
    }

    internal static async Task EnsureNonEmptyAsync(Guid versionId, string? familyCode,
        ICompetencyDefinitionRepository competencies, CancellationToken ct)
    {
        if (RequiresReview(familyCode) && !await competencies.Query(false)
            .AnyAsync(x => x.ReferentialVersionId == versionId && x.Active, ct))
            throw new ConflictApplicationException(ErrorKeys.ReferentialCompetenciesRequired);
    }
}
