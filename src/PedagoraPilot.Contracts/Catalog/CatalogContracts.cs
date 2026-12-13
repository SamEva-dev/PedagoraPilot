namespace PedagoraPilot.Contracts.Catalog;
public sealed record ProgramFamilyDto(Guid Id, string Code, string Name, string Icon, bool Active);
public sealed record TrainingProgramDto(Guid Id, string Key, string Code, string Name, string FamilyCode, string Category, string Icon, string DescriptionKey, int DurationHours, string Status, IReadOnlyCollection<string> EnabledModules, IReadOnlyCollection<string> SiteKeys, string? ReferenceVersion, Guid? ResponsibleTrainerAuthGateUserId = null, string? ResponsibleTrainerDisplayName = null)
{
    // Read-only visibility metadata. Only a scoped catalogue response (or
    // creation in that same unrestricted organization) may grant it.
    public bool CanViewWithoutOffering { get; init; }
}
public sealed record ProgramOfferingDto(Guid Id, string Key, Guid SiteId, string SiteKey, Guid ProgramId, string ProgramKey, bool Active);
public sealed record CreateProgramRequest(
    string FamilyCode,
    string Code,
    string Name,
    string DescriptionKey,
    string? ReferenceVersion,
    string Icon,
    int DurationHours,
    string Status,
    IReadOnlyCollection<string> EnabledModules,
    string? ExternalKey,
    string? ReferentialVersion = null)
{
    public string EffectiveReferenceVersion =>
        !string.IsNullOrWhiteSpace(ReferenceVersion)
            ? ReferenceVersion.Trim()
            : (ReferentialVersion ?? string.Empty).Trim();
}

public sealed record UpdateProgramRequest(
    string FamilyCode,
    string Name,
    string DescriptionKey,
    string? ReferenceVersion,
    string Icon,
    int DurationHours,
    string Status,
    IReadOnlyCollection<string> EnabledModules,
    string? ReferentialVersion = null)
{
    public string EffectiveReferenceVersion =>
        !string.IsNullOrWhiteSpace(ReferenceVersion)
            ? ReferenceVersion.Trim()
            : (ReferentialVersion ?? string.Empty).Trim();
}
public sealed record ChangeProgramStatusRequest(string Status);
public sealed record SetProgramOfferingRequest(bool Active);
public sealed record ReferentialVersionDto(Guid Id, string Key, Guid ReferentialId, Guid ProgramId, string ProgramKey, string Code, string Name, string Version, string? CertificationCode, string Status, DateOnly EffectiveFrom, DateOnly? EffectiveTo, int TotalHours, int SheetCount, int RequiredDocumentCount, IReadOnlyCollection<string> EnabledModules, string? NotesKey, string? FamilyCode = null);
public sealed record CreateReferentialVersionRequest(string Version, string? CertificationCode, DateOnly EffectiveFrom, int TotalHours, int SheetCount, int RequiredDocumentCount, IReadOnlyCollection<string> EnabledModules, string? NotesKey, string? ExternalKey, bool Publish = false, Guid? SourceVersionId = null);
public sealed record ReferentialCompetencyDetailDto(Guid Id, Guid? ParentId, string Code, string Title, string Kind, int SortOrder);
public sealed record ReferentialCertificationStepDetailDto(Guid Id, string Code, string Title, string Kind, int DurationMinutes, int SortOrder);
public sealed record ReferentialLinkedCohortDto(Guid Id, string Key, string Name, string SiteName, DateOnly StartDate, DateOnly EndDate, int StudentCount, string Status);
public sealed record ReferentialVersionDetailsDto(Guid VersionId, int TopicCount, IReadOnlyCollection<ReferentialCompetencyDetailDto> Competencies, IReadOnlyCollection<string> WorkplacePeriodTypes, string CertificationSchemeName, IReadOnlyCollection<ReferentialCertificationStepDetailDto> CertificationSteps, IReadOnlyCollection<ReferentialLinkedCohortDto> LinkedCohorts,
    IReadOnlyCollection<TrainingVolumeRequirementDto>? Volumes = null, IReadOnlyCollection<TrainingPlacementRequirementDto>? Placements = null, IReadOnlyCollection<string>? PublicationBlockers = null);
public sealed record TrainingVolumeRequirementDto(string Code, string Label, string Category, int Hours, bool Mandatory);
public sealed record TrainingPlacementRequirementDto(string Code, string Label, int Hours, bool Mandatory, string? Objective);

public sealed record AssignProgramResponsibleRequest(Guid AuthGateUserId);
