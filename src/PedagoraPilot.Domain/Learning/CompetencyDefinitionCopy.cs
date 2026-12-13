using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Domain.Learning;

public static class CompetencyDefinitionCopy
{
    public static IReadOnlyCollection<CompetencyDefinition> ToVersion(
        Guid sourceVersionId, Guid targetVersionId, IReadOnlyCollection<CompetencyDefinition> definitions)
    {
        if (sourceVersionId == Guid.Empty || targetVersionId == Guid.Empty || sourceVersionId == targetVersionId
            || definitions.Any(x => x.ReferentialVersionId != sourceVersionId)
            || definitions.Select(x => x.Id).Distinct().Count() != definitions.Count)
            throw new DomainException("REFERENTIAL_CLONE_HIERARCHY_INVALID");
        var byId = definitions.ToDictionary(x => x.Id);
        // Validate the existing two-level catalogue before constructing any target row.
        foreach (var row in definitions.Where(x => x.ParentId.HasValue))
        {
            if (!byId.TryGetValue(row.ParentId!.Value, out var parent) || parent.ParentId.HasValue)
                throw new DomainException("REFERENTIAL_CLONE_HIERARCHY_INVALID");
        }
        var copied = new Dictionary<CompetencyDefinitionId, CompetencyDefinition>();
        foreach (var row in definitions.OrderBy(x => x.ParentId.HasValue).ThenBy(x => x.SortOrder).ThenBy(x => x.Code))
        {
            CompetencyDefinitionId? parent = row.ParentId.HasValue ? copied[row.ParentId.Value].Id : null;
            // External keys may be used as identities by older clients. Never duplicate them.
            copied.Add(row.Id, CompetencyDefinition.Create(targetVersionId, parent, row.Code, row.Title,
                row.Kind, row.SortOrder, row.Active, evaluationCriteria: row.EvaluationCriteria));
        }
        return copied.Values.ToArray();
    }
}
