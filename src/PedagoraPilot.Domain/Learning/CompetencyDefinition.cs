using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Domain.Learning;
public sealed class CompetencyDefinition : AggregateRoot<CompetencyDefinitionId>
{
    private CompetencyDefinition()
    {
    }

    private CompetencyDefinition(CompetencyDefinitionId id, Guid referentialVersionId, CompetencyDefinitionId? parentId, string code, string title, CompetencyKind kind, int sortOrder, bool active, string? externalKey) : base(id)
    {
        if (referentialVersionId == Guid.Empty)
            throw new DomainException("COMPETENCY_REFERENTIAL_VERSION_REQUIRED");
        ReferentialVersionId = referentialVersionId;
        ParentId = parentId;
        Code = NormalizeRequired(code, "COMPETENCY_CODE_REQUIRED", 80).ToUpperInvariant();
        Title = NormalizeRequired(title, "COMPETENCY_TITLE_REQUIRED", 300);
        if (!Enum.IsDefined(kind))
            throw new DomainException("COMPETENCY_KIND_INVALID");
        Kind = kind;
        SortOrder = sortOrder;
        Active = active;
        ExternalKey = NormalizeOptional(externalKey, 120);
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public Guid ReferentialVersionId { get; private set; }
    public CompetencyDefinitionId? ParentId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Title { get; private set; } = string.Empty;
    public CompetencyKind Kind { get; private set; }
    public string? EvaluationCriteria { get; private set; }
    public int SortOrder { get; private set; }
    public bool Active { get; private set; }
    public string? ExternalKey { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public long Version { get; private set; }

    public static CompetencyDefinition Create(Guid referentialVersionId, CompetencyDefinitionId? parentId, string code, string title, CompetencyKind kind, int sortOrder, bool active = true, string? externalKey = null, string? evaluationCriteria = null)
    {
        var entity = new CompetencyDefinition(CompetencyDefinitionId.New(), referentialVersionId, parentId, code, title, kind, sortOrder, active, externalKey);
        entity.EvaluationCriteria = NormalizeCriteria(evaluationCriteria);
        return entity;
    }
    public void Update(CompetencyDefinitionId? parentId, string code, string title, CompetencyKind kind, int sortOrder, bool active, string? evaluationCriteria = null)
    {
        var criteria = evaluationCriteria is null ? EvaluationCriteria : NormalizeCriteria(evaluationCriteria);
        if (parentId.HasValue && parentId.Value == Id)
            throw new DomainException("COMPETENCY_PARENT_INVALID");
        ParentId = parentId;
        Code = NormalizeRequired(code, "COMPETENCY_CODE_REQUIRED", 80).ToUpperInvariant();
        Title = NormalizeRequired(title, "COMPETENCY_TITLE_REQUIRED", 300);
        if (!Enum.IsDefined(kind))
            throw new DomainException("COMPETENCY_KIND_INVALID");
        Kind = kind;
        SortOrder = sortOrder;
        Active = active;
        EvaluationCriteria = criteria;
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
    }
    private static string? NormalizeCriteria(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = string.Join("\n", value.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0));
        if (normalized.Length > 8000) throw new DomainException("COMPETENCY_CRITERIA_TOO_LONG");
        return normalized;
    }

    private static string NormalizeRequired(string value, string key, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException(key);
        var v = value.Trim();
        if (v.Length > max)
            throw new DomainException(key);
        return v;
    }

    private static string? NormalizeOptional(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var v = value.Trim();
        return v.Length <= max ? v : v[..max];
    }
}
