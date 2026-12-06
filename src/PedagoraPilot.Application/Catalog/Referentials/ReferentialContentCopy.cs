using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;

namespace PedagoraPilot.Application.Catalog.Referentials;

// Called only by the transactional create command, after source authorization.
internal static class ReferentialContentCopy
{
    internal static async Task CopyAsync(Guid sourceId, Guid targetId,
        ICompetencyDefinitionRepository competencies, IPedagogicalTopicRepository topics,
        IWorkplaceActivityDefinitionRepository activities, IWorkplaceDocumentRequirementRepository documents,
        ICertificationSchemeRepository schemes, IDeaReferentialStructureRepository structures, CancellationToken ct)
    {
        var definitions = await competencies.Query(false).Where(x => x.ReferentialVersionId == sourceId).ToArrayAsync(ct);
        IReadOnlyCollection<CompetencyDefinition> copied;
        try { copied = CompetencyDefinitionCopy.ToVersion(sourceId, targetId, definitions); }
        catch (DomainException ex) when (ex.Message == ErrorKeys.ReferentialCloneHierarchyInvalid)
        { throw new ConflictApplicationException(ErrorKeys.ReferentialCloneHierarchyInvalid); }
        foreach (var row in copied) await competencies.AddAsync(row, ct);
        foreach (var row in await topics.Query(false).Where(x => x.ReferentialVersionId == sourceId).ToArrayAsync(ct))
            await topics.AddAsync(PedagogicalTopic.Create(targetId, row.Code, row.Number, row.Title, row.Category,
                row.DurationMinutes, row.Reference, row.Active, null, row.Objective, row.Example, row.Correction), ct);
        foreach (var row in await activities.Query(false).Where(x => x.ReferentialVersionId == sourceId).ToArrayAsync(ct))
            await activities.AddAsync(row.CopyToVersion(targetId), ct);
        foreach (var row in await documents.Query(false).Where(x => x.ReferentialVersionId == sourceId).ToArrayAsync(ct))
            await documents.AddAsync(row.CopyToVersion(targetId), ct);

        // Copy current scheme definitions only, not archived schemes or any exam/candidate data.
        // Every copy starts in Draft; a separate certification publication is required.
        var schemeRows = await schemes.Query(false).Include(x => x.Units).Include(x => x.Steps)
            .Where(x => x.ReferentialVersionId == sourceId && x.Status != CertificationSchemeStatus.Archived).ToArrayAsync(ct);
        foreach (var row in schemeRows)
        {
            var copy = CertificationScheme.Create(targetId, row.Code, row.Name);
            var units = row.Units.ToDictionary(x => x.Id, x => copy.AddUnit(x.Code, x.Title, x.SortOrder).Id);
            foreach (var step in row.Steps)
            {
                CertificationUnitId? unit = step.UnitId.HasValue ? units[step.UnitId.Value] : null;
                copy.AddStep(unit, step.Code, step.Title, step.Kind, step.DurationMinutes, step.SortOrder);
            }
            await schemes.AddAsync(copy, ct);
        }
        var structure = await structures.ByVersionAsync(sourceId, false, ct);
        if (structure is not null)
        {
            // DEA links inside JSON use local block codes and competency numbers.
            // Keep the content unchanged, validate it, and allocate a new version-scoped row.
            using var json = JsonDocument.Parse(structure.ContentJson);
            DeaStructureValidation.Validate(json.RootElement);
            await structures.AddAsync(DeaReferentialStructure.Create(targetId, structure.ContentJson, DateTime.UtcNow), ct);
        }
    }
}
