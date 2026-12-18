namespace PedagoraPilot.Contracts.Training;
public sealed record TrainingSessionDto(Guid Id, Guid OrganizationId, Guid SiteId, Guid CohortId, string Type, string Modality, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string TimeZoneId, string? TrainerAuthGateUserId, string? TrainerDisplayName, string? Location, string? Objective, string? Supports, string? Comments, string Status, string AudienceMode, IReadOnlyCollection<Guid> ParticipantEnrollmentIds, int PlannedMinutes, int ExpectedLearners, int PresentLearners, string? ExternalKey, IReadOnlyCollection<Guid>? WorkedCompetencyIds = null)
{
    public bool HasActivePerformance { get; init; }
    public DateTimeOffset? ActivePerformanceUntilUtc { get; init; }
    public DateTimeOffset? ActualEndedAtUtc { get; init; }
    public long? OvertimeSeconds { get; init; }
    public string? LifecycleReason { get; init; }
}
public sealed record SessionLifecycleRequest(string? Reason);

public sealed record CreateTrainingSessionRequest(Guid CohortId, string Type, string Modality, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string TimeZoneId, string? TrainerAuthGateUserId, string? TrainerDisplayName, string? Location, string? Objective, string? Supports, string? Comments, string AudienceMode, IReadOnlyCollection<Guid>? ParticipantEnrollmentIds, string? ExternalKey, IReadOnlyCollection<Guid>? WorkedCompetencyIds = null);
public sealed record UpdateTrainingSessionRequest(string Type, string Modality, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string TimeZoneId, string? TrainerAuthGateUserId, string? TrainerDisplayName, string? Location, string? Objective, string? Supports, string? Comments, string AudienceMode, IReadOnlyCollection<Guid>? ParticipantEnrollmentIds, IReadOnlyCollection<Guid>? WorkedCompetencyIds = null);
public sealed record AttendanceEntryDto(Guid EnrollmentId, Guid LearnerProfileId, Guid PersonId, string FirstName, string LastName, string DisplayName, string Status, DateTimeOffset? ArrivalAtUtc, DateTimeOffset? DepartureAtUtc, int ExpectedMinutes, int PresentMinutes, int MissedMinutes, int CatchupMinutes, bool AddToCatchup, string? Comment);
public sealed record AttendanceSheetDto(Guid Id, Guid SessionId, Guid CohortId, int ExpectedMinutes, int PresentCount, int LateCount, int AbsentCount, int ExcusedCount, int TotalMissedMinutes, IReadOnlyCollection<AttendanceEntryDto> Entries)
{
    public string? SessionComment { get; init; }
}
public sealed record AttendanceEntryUpdateRequest(Guid EnrollmentId, string Status, DateTimeOffset? ArrivalAtUtc, DateTimeOffset? DepartureAtUtc, int? PresentMinutes, bool AddToCatchup, string? Comment);
public sealed record SaveAttendanceRequest(IReadOnlyCollection<AttendanceEntryUpdateRequest> Entries, string? AuditReason = null, string? SessionComment = null, bool UpdateSessionComment = false);
