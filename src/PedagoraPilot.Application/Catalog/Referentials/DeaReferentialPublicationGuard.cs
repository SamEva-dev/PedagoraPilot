using System.Text.Json;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;

namespace PedagoraPilot.Application.Catalog.Referentials;

/// <summary>
/// Publication-only guard. Editing Draft JSON remains progressive and permissive.
/// The DEA structure JSON, not the independent generic competency definitions, is authoritative.
/// </summary>
internal static class DeaReferentialPublicationGuard
{
    internal static async Task EnsureCanPublishAsync(
        TrainingProgram program, Guid versionId,
        IProgramFamilyRepository families,
        IDeaReferentialStructureRepository structures,
        CancellationToken ct)
    {
        var family = await families.GetByCodeAsync("EMERGENCY_MEDICAL", false, ct);
        if (family is null || program.FamilyId != family.Id) return;

        var saved = await structures.ByVersionAsync(versionId, false, ct);
        if (saved is null || string.IsNullOrWhiteSpace(saved.ContentJson))
            throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");

        JsonDocument document;
        try { document = JsonDocument.Parse(saved.ContentJson); }
        catch (JsonException) { throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !HasCount(root, "blocks", 5)
                || !HasCount(root, "competencies", 11)
                || !HasCount(root, "modules", 10)
                || !HasCount(root, "assessmentByBlock", 5)
                || !HasCount(root, "stages", 3))
                throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");

            // Existing structural validators enforce unique IDs, relationships and hour totals.
            // Keep this as an additional publication gate, not a replacement for Draft validation.
            try { DeaStructureValidation.Validate(root); }
            catch (ConflictApplicationException)
            {
                throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
            }

            // Draft authoring allows a partial stage-hour total. Publication does not.
            if (root.GetProperty("stages").EnumerateArray().Sum(x => x.GetProperty("hours").GetInt32()) != 245
                || root.GetProperty("modules").EnumerateArray().Sum(x => x.GetProperty("hours").GetInt32()) != 553
                || new[] { "blocks", "competencies", "modules" }.Any(section =>
                    root.GetProperty(section).EnumerateArray().Any(row => !HasLabel(row))))
                throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");

            // A fully populated set of modules/stages and the validated totals are prerequisites.
            // Regulatory approval of the content remains a separate manual control.
            var competencyNumbers = root.GetProperty("competencies").EnumerateArray()
                .Select(x => x.GetProperty("number").GetInt32()).ToHashSet();
            if (competencyNumbers.Count != 11 || !Enumerable.Range(1, 11).All(competencyNumbers.Contains)
                || !root.GetProperty("modules").EnumerateArray().All(HasExpectedModuleLinks)
                || !root.GetProperty("modules").EnumerateArray().All(HasExpectedModuleHours)
                || !HasExpectedBlockDistribution(root.GetProperty("blocks"))
                || !root.GetProperty("stages").EnumerateArray().Select(x => x.GetProperty("hours").GetInt32())
                    .OrderBy(x => x).SequenceEqual(new[] { 70, 70, 105 }))
                throw new ConflictApplicationException("DEA_REFERENTIAL_STRUCTURE_INCOMPLETE");
        }
    }

    // Full training curriculum: arrêté du 11 avril 2022, annexes II and III.
    // These are publication-only checks; draft saves remain progressive.
    private static readonly int[] ExpectedModuleHours = [70, 70, 35, 105, 105, 7, 21, 35, 35, 70];
    private static readonly int[][] ExpectedBlocks = [[1, 2, 3], [4, 5], [6, 7], [8, 9], [10, 11]];

    private static bool HasExpectedModuleHours(JsonElement module)
    {
        var number = module.GetProperty("number").GetInt32();
        return number is >= 1 and <= 10 && module.GetProperty("hours").GetInt32() == ExpectedModuleHours[number - 1];
    }

    private static bool HasExpectedBlockDistribution(JsonElement blocks)
    {
        // Codes and order are local authoring conventions. Check the five exact sets,
        // not an assumed code format. Labels and stage type semantics require human review.
        var actual = blocks.EnumerateArray().Select(b => b.GetProperty("competencyNumbers")
            .EnumerateArray().Select(x => x.GetInt32()).ToHashSet()).ToArray();
        return actual.Length == ExpectedBlocks.Length
            && ExpectedBlocks.All(expected => actual.Count(group => group.SetEquals(expected)) == 1);
    }

    // DEA-DATA-001 / RNCP36542 mapping, by pedagogical number (not by display code).
    private static bool HasExpectedModuleLinks(JsonElement module)
    {
        var number = module.GetProperty("number").GetInt32();
        if (!module.TryGetProperty("competencyNumbers", out var references)
            || references.ValueKind != JsonValueKind.Array) return false;
        int[] expected = number == 8 ? [8, 9] : [number > 8 ? number + 1 : number];
        // Validate has already rejected invalid and duplicate references.
        return references.GetArrayLength() == expected.Length
            && references.EnumerateArray().Select(x => x.GetInt32()).ToHashSet().SetEquals(expected);
    }

    private static bool HasLabel(JsonElement row) => new[] { "label", "title", "name" }.Any(property =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString()));

    private static bool HasCount(JsonElement root, string name, int count) =>
        root.TryGetProperty(name, out var items)
        && items.ValueKind == JsonValueKind.Array
        && items.GetArrayLength() == count;
}
