using PedagoraPilot.Domain.Catalog.Events;
using PedagoraPilot.Domain.Common;

namespace PedagoraPilot.Domain.Catalog;
public sealed class ReferentialVersion : AggregateRoot
{
    private readonly List<string> _capabilities = [];
    private ReferentialVersion()
    {
    }

    private ReferentialVersion(Guid id, Guid referentialId, string versionLabel, string? certificationCode, DateOnly effectiveFrom, int totalHours, int sheetCount, int requiredDocumentCount, string? notesKey, string? externalKey) : base(id)
    {
        ReferentialId = referentialId;
        VersionLabel = versionLabel.Trim();
        CertificationCode = certificationCode?.Trim();
        EffectiveFrom = effectiveFrom;
        TotalHours = totalHours;
        SheetCount = sheetCount;
        RequiredDocumentCount = requiredDocumentCount;
        NotesKey = notesKey;
        ExternalKey = externalKey;
        Status = ReferentialVersionStatus.Draft;
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public Guid ReferentialId { get; private set; }
    public string VersionLabel { get; private set; } = string.Empty;
    public string? CertificationCode { get; private set; }
    public string? Registry { get; private set; }
    public string? QualificationLevel { get; private set; }
    public string? Certifier { get; private set; }
    public string? NsfCode { get; private set; }
    public string? Formacode { get; private set; }
    public string? PreviousCertificationCode { get; private set; }
    public string? OfficialSource { get; private set; }
    public DateOnly? RegulatoryFrom { get; private set; }
    public DateOnly? RegulatoryTo { get; private set; }
    public ReferentialVersionStatus Status { get; private set; }
    public DateOnly EffectiveFrom { get; private set; }
    public DateOnly? EffectiveTo { get; private set; }
    public int TotalHours { get; private set; }
    public string? TrainingRequirementsJson { get; private set; }
    public ReferentialTrainingRequirements GetTrainingRequirements() => TrainingRequirementsJson is null
        ? ReferentialTrainingRequirements.Empty
        : System.Text.Json.JsonSerializer.Deserialize<ReferentialTrainingRequirements>(TrainingRequirementsJson) ?? throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
    public void SetTrainingRequirements(ReferentialTrainingRequirements value, Guid? organizationId = null)
    {
        if (Status != ReferentialVersionStatus.Draft) throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        TrainingRequirementsJson = System.Text.Json.JsonSerializer.Serialize(ReferentialTrainingRequirements.Normalize(value, TotalHours));
        Version++; UpdatedAtUtc = DateTime.UtcNow;
        if (organizationId.HasValue) RaiseDomainEvent(new ReferentialTrainingRequirementsChangedDomainEvent(organizationId.Value));
    }

    public int SheetCount { get; private set; }
    public int RequiredDocumentCount { get; private set; }
    public string? NotesKey { get; private set; }
    public string? ExternalKey { get; private set; }
    public DateTime? PublishedAtUtc { get; private set; }
    public IReadOnlyCollection<string> Capabilities => _capabilities.AsReadOnly();
    public bool CapabilitiesChanged { get; private set; }
    public void SetDraftCapabilities(IEnumerable<string> capabilities, Guid? organizationId)
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        var values = capabilities.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (values.Length == 0 || values.Any(x => x.Length > 80))
            throw new DomainException("PROGRAM_CAPABILITIES_REQUIRED");
        _capabilities.Clear();
        _capabilities.AddRange(values);
        CapabilitiesChanged = true;
        Version++; UpdatedAtUtc = DateTime.UtcNow;
        if (organizationId.HasValue) RaiseDomainEvent(new ReferentialModulesChangedDomainEvent(organizationId.Value));
    }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public long Version { get; private set; }

    public static ReferentialVersion CreateDraft(Guid referentialId, string versionLabel, string? certificationCode, DateOnly effectiveFrom, int totalHours, int sheetCount, int requiredDocumentCount, IEnumerable<string> capabilities, string? notesKey = null, string? externalKey = null)
    {
        if (totalHours <= 0)
            throw new DomainException("REFERENTIAL_TOTAL_HOURS_INVALID");
        var x = new ReferentialVersion(Guid.NewGuid(), referentialId, versionLabel, certificationCode, effectiveFrom, totalHours, sheetCount, requiredDocumentCount, notesKey, externalKey);
        x._capabilities.AddRange(capabilities.Distinct(StringComparer.OrdinalIgnoreCase));
        x.RaiseDomainEvent(new ReferentialVersionCreatedDomainEvent(x.Id, referentialId));
        return x;
    }

    // A competency mutation participates in the same optimistic concurrency check
    // as publication, through the tracked referential version row.
    public void RegisterCertificationChange()
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        Version++;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    // Archiving is a lifecycle operation, not a change to published exam definitions.
    public void RegisterCertificationArchive(bool hasReplacement)
    {
        if (Status == ReferentialVersionStatus.Archived)
            throw new DomainException("CERTIFICATION_PARENT_ARCHIVED");
        if (Status == ReferentialVersionStatus.Active && !hasReplacement)
            throw new DomainException("CERTIFICATION_LAST_PUBLISHED_SCHEME");
        Version++;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void RegisterCompetencyChange()
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_COMPETENCIES_READ_ONLY");
        Version++;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void RegisterDeaStructureChange(Guid? organizationId, DateTime utcNow)
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        Version++;
        UpdatedAtUtc = utcNow;
        // Tenant-scoped invalidation only: do not broadcast pedagogical content or
        // version identifiers to other members of the organization.
        if (organizationId.HasValue)
            RaiseDomainEvent(new DeaStructureChangedDomainEvent(organizationId.Value));
    }

    public void SetRegulatoryIdentity(string? registry, string? qualificationLevel, string? certifier, string? nsfCode, string? formacode, string? previousCertificationCode, string? officialSource, DateOnly? regulatoryFrom, DateOnly? regulatoryTo)
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        if (regulatoryFrom.HasValue && regulatoryTo.HasValue && regulatoryFrom.Value > regulatoryTo.Value)
            throw new DomainException("REFERENTIAL_REGULATORY_DATES_INVALID");
        static string? Clean(string? value, int max)
        {
            var result = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (result?.Length > max) throw new DomainException("REFERENTIAL_REGULATORY_LENGTH_INVALID");
            return result;
        }
        // Validate every value before changing the aggregate.
        var values = new[] { Clean(registry, 80), Clean(qualificationLevel, 80), Clean(certifier, 240), Clean(nsfCode, 80), Clean(formacode, 80), Clean(previousCertificationCode, 80), Clean(officialSource, 1000) };
        Registry = values[0]; QualificationLevel = values[1]; Certifier = values[2];
        NsfCode = values[3]; Formacode = values[4]; PreviousCertificationCode = values[5]; OfficialSource = values[6];
        RegulatoryFrom = regulatoryFrom; RegulatoryTo = regulatoryTo;
        Version++; UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Publish(DateTime utcNow)
    {
        if (Status != ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_VERSION_NOT_DRAFT");
        Status = ReferentialVersionStatus.Active;
        Version++;
        PublishedAtUtc = utcNow;
        UpdatedAtUtc = utcNow;
        RaiseDomainEvent(new ReferentialVersionPublishedDomainEvent(Id, ReferentialId));
    }

    public void Archive(DateOnly effectiveTo)
    {
        if (Status == ReferentialVersionStatus.Draft)
            throw new DomainException("REFERENTIAL_DRAFT_CANNOT_ARCHIVE");
        if (effectiveTo < EffectiveFrom)
            throw new DomainException("REFERENTIAL_ARCHIVE_DATE_INVALID");
        Status = ReferentialVersionStatus.Archived;
        Version++;
        EffectiveTo = effectiveTo;
        UpdatedAtUtc = DateTime.UtcNow;
    }
}
