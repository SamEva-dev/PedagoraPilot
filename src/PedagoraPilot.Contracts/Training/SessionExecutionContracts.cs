namespace PedagoraPilot.Contracts.Training;

public sealed record ExecutionSessionChoice(Guid Id, Guid CohortId, string Title, string Type, string Status, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc)
{
    public bool? HasActivePerformance { get; init; }
    public string? TrainerDisplayName { get; init; }
    public string? StartedByName { get; init; }
    public DateTimeOffset? ActualStartedAtUtc { get; init; }
    public DateTimeOffset? ActualEndedAtUtc { get; init; }
    public string? EndedByName { get; init; }
    public string? LifecycleReason { get; init; }
    public long? OvertimeSeconds { get; init; }
}
public sealed record ExecutionLearnerChoice(Guid Id, string Name);
public sealed record ExecutionCatalogChoice(Guid Id, string Code, string Title);
public sealed record ExecutionAssessmentDto(Guid Id, Guid CompetencyId, string Level, string? Comment, string EvaluatorName, DateTimeOffset EvaluatedAtUtc)
{
    public string? Positive { get; init; }
    public string? Difficulty { get; init; }
    public string? NextGoal { get; init; }
}
public sealed record SessionPerformanceDto(Guid Id, Guid? EnrollmentId, string PerformerName, string Kind, string Theme,
    Guid? TopicId, string? TopicTitle, IReadOnlyCollection<ExecutionCatalogChoice> Competencies, string StartedByName,
    DateTimeOffset StartedAtUtc, DateTimeOffset? EndedAtUtc, string? Observation, IReadOnlyCollection<ExecutionAssessmentDto> Assessments)
{
    public string? EndedByName { get; init; }
    public bool EndedAutomatically { get; init; }
}
public sealed record SessionExecutionDto(ExecutionSessionChoice Session, bool CanManage, bool CanEvaluate, bool CanStop,
    IReadOnlyCollection<ExecutionLearnerChoice> Learners, IReadOnlyCollection<ExecutionCatalogChoice> Competencies,
    IReadOnlyCollection<ExecutionCatalogChoice> Topics, IReadOnlyCollection<SessionPerformanceDto> Performances, DateTimeOffset ServerNowUtc)
{
    public bool CanOpenAttendance { get; init; }
    public bool CanEndLifecycle { get; init; }
}
public sealed record BeginPerformanceRequest(Guid PerformanceId, Guid? EnrollmentId, string Kind, string Theme, Guid? TopicId, IReadOnlyCollection<Guid>? CompetencyIds);
public sealed record EndPerformanceRequest(string? Observation);
public sealed record AssessPerformanceRequest(Guid AssessmentId, Guid CompetencyId, string Level, string? Comment)
{
    public string? Positive { get; init; }
    public string? Difficulty { get; init; }
    public string? NextGoal { get; init; }
}
public sealed record LearnerPerformanceHistoryDto(ExecutionSessionChoice Session, SessionPerformanceDto Performance);
