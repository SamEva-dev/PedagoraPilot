namespace PedagoraPilot.Contracts.Certification;
public sealed record CertificationUnitDto(Guid Id, string Code, string Title, int SortOrder);
public sealed record CertificationStepDto(Guid Id, Guid? UnitId, string Code, string Title, string Kind, int DurationMinutes, int SortOrder);
public sealed record CertificationSchemeDto(Guid Id, Guid ReferentialVersionId, string Code, string Name, string Status, DateOnly? EffectiveFrom, DateOnly? EffectiveTo, IReadOnlyCollection<CertificationUnitDto> Units, IReadOnlyCollection<CertificationStepDto> Steps)
{
    public long Version { get; init; }
}

public sealed record CertificationExamSessionDto(Guid Id, Guid OrganizationId, Guid SiteId, Guid CohortId, Guid SchemeId, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string? Venue, string Status)
{
    public DateTimeOffset? JuryAccessValidFromUtc { get; init; }
    public DateTimeOffset? JuryAccessValidUntilUtc { get; init; }
}
public sealed record CertificationAssessmentDto(Guid Id, Guid StepDefinitionId, string JuryDisplayName, string Outcome, decimal? Score, string? Comment, DateTimeOffset RecordedAtUtc);
public sealed record CertificationCandidateDto(Guid Id, Guid ExamSessionId, Guid EnrollmentId, string Status, bool? Eligible, string Decision, string? DecisionComment, DateTime? DecisionAtUtc, IReadOnlyCollection<CertificationAssessmentDto> Assessments)
{
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string CandidateNumber { get; init; } = string.Empty;
}
public sealed record JuryAssignmentDto(Guid Id, Guid ExamSessionId, Guid AuthGateUserId, string DisplayName, string Role, DateTimeOffset AssignedAtUtc)
{
    public DateTimeOffset? AccessValidFromUtc { get; init; }
    public DateTimeOffset? AccessValidUntilUtc { get; init; }
}
public sealed record CreateCertificationExamSessionRequest(Guid CohortId, Guid SchemeId, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string? Venue);
public sealed record AssignJuryRequest(Guid AuthGateUserId, string DisplayName, string Role);
public sealed record EvaluateEligibilityRequest(bool Eligible, IReadOnlyCollection<string>? Blockers);
public sealed record RecordCertificationAssessmentRequest(Guid StepDefinitionId, string JuryDisplayName, string Outcome, decimal? Score, string? Comment, string? AuditReason = null);
public sealed record RecordCertificationAssessmentBatchRequest(IReadOnlyCollection<RecordCertificationAssessmentRequest>? Assessments, bool Finalize, string? AuditReason = null);
public sealed record RecordCertificationDecisionRequest(string Decision, string? Comment);

public sealed record CreateCertificationSchemeRequest(Guid ReferentialVersionId, string Code, string Name);
public sealed record AddCertificationUnitRequest(string Code, string Title, int SortOrder);
public sealed record AddCertificationStepRequest(Guid? UnitId, string Code, string Title, string Kind, int DurationMinutes, int SortOrder);
public sealed record PublishCertificationSchemeRequest(DateOnly EffectiveFrom, DateOnly? EffectiveTo);

public sealed record UpdateCertificationUnitRequest(string Code, string Title, int SortOrder, long ExpectedVersion);
public sealed record UpdateCertificationStepRequest(Guid? UnitId, string Code, string Title, string Kind, int DurationMinutes, int SortOrder, long ExpectedVersion);

public sealed record UpdateCertificationSchemeRequest(string Code, string Name, long ExpectedVersion);
public sealed record DuplicateCertificationSchemeRequest(string Code, string Name, long ExpectedVersion);
public sealed record ArchiveCertificationSchemeRequest(long ExpectedVersion);
