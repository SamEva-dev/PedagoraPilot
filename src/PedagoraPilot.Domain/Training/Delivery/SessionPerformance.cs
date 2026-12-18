using PedagoraPilot.Domain.Learning;

namespace PedagoraPilot.Domain.Training.Delivery;

// Immutable records stored on the session aggregate. IDs and labels are snapshots:
// renaming a catalog item cannot change the historical record of an executed session.
public sealed record PerformanceCompetency(Guid Id, string Code, string Title);
public sealed record PerformanceAssessment(Guid Id, Guid CompetencyId, CompetencyLevel Level,
    string? Comment, Guid EvaluatorId, string EvaluatorName, DateTimeOffset EvaluatedAtUtc)
{
    public string? Positive { get; init; }
    public string? Difficulty { get; init; }
    public string? NextGoal { get; init; }
}
public sealed record SessionPerformance(Guid Id, Guid? EnrollmentId, string PerformerName,
    string Kind, string Theme, Guid? TopicId, string? TopicTitle,
    PerformanceCompetency[] Competencies, Guid StartedBy, string StartedByName,
    DateTimeOffset StartedAtUtc, DateTimeOffset? EndedAtUtc, Guid? EndedBy,
    string? Observation, PerformanceAssessment[] Assessments)
{
    public string? EndedByName { get; init; }
    public bool EndedAutomatically { get; init; }
}
