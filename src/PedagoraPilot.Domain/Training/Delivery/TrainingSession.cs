using System.Text.Json;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training.Delivery.Events;

namespace PedagoraPilot.Domain.Training.Delivery;
public sealed class TrainingSession : AggregateRoot<TrainingSessionId>
{
    private readonly List<TrainingSessionParticipant> _participants = [];
    private TrainingSession()
    {
    }

    private TrainingSession(TrainingSessionId id, Guid organizationId, Guid siteId, CohortId cohortId, TrainingSessionType type, TrainingSessionModality modality, string title, DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc, string timeZoneId, string? trainerAuthGateUserId, string? trainerDisplayName, string? location, string? objective, string? supports, string? comments, SessionAudienceMode audienceMode, IEnumerable<EnrollmentId>? participantEnrollmentIds, string? externalKey) : base(id)
    {
        if (organizationId == Guid.Empty)
            throw new DomainException("SESSION_ORGANIZATION_REQUIRED");
        if (siteId == Guid.Empty)
            throw new DomainException("SESSION_SITE_REQUIRED");
        if (cohortId.IsEmpty)
            throw new DomainException("SESSION_COHORT_REQUIRED");
        ValidatePeriod(startsAtUtc, endsAtUtc);
        OrganizationId = organizationId;
        SiteId = siteId;
        CohortId = cohortId;
        Type = type;
        Modality = modality;
        Title = NormalizeRequired(title, "SESSION_TITLE_REQUIRED", 240);
        StartsAtUtc = startsAtUtc.ToUniversalTime();
        EndsAtUtc = endsAtUtc.ToUniversalTime();
        TimeZoneId = NormalizeRequired(timeZoneId, "SESSION_TIMEZONE_REQUIRED", 100);
        TrainerAuthGateUserId = NormalizeOptional(trainerAuthGateUserId, 200);
        TrainerDisplayName = NormalizeOptional(trainerDisplayName, 200);
        Location = NormalizeOptional(location, 240);
        Objective = NormalizeOptional(objective, 2000);
        Supports = NormalizeOptional(supports, 2000);
        Comments = NormalizeOptional(comments, 4000);
        AudienceMode = audienceMode;
        SetParticipants(audienceMode, participantEnrollmentIds);
        ExternalKey = NormalizeOptional(externalKey, 100);
        Status = TrainingSessionStatus.Planned;
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public Guid OrganizationId { get; private set; }
    public Guid SiteId { get; private set; }
    public CohortId CohortId { get; private set; }
    public TrainingSessionType Type { get; private set; }
    public TrainingSessionModality Modality { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public DateTimeOffset StartsAtUtc { get; private set; }
    public DateTimeOffset EndsAtUtc { get; private set; }
    public string TimeZoneId { get; private set; } = "Europe/Paris";
    public string? TrainerAuthGateUserId { get; private set; }
    public string? TrainerDisplayName { get; private set; }
    public string? Location { get; private set; }
    public string? Objective { get; private set; }
    public string? Supports { get; private set; }
    public string? Comments { get; private set; }
    public TrainingSessionStatus Status { get; private set; }
    public SessionAudienceMode AudienceMode { get; private set; }
    public IReadOnlyCollection<TrainingSessionParticipant> Participants => _participants.AsReadOnly();
    public string LifecycleJson { get; private set; } = "{}";
    public SessionLifecycle ReadLifecycle() => JsonSerializer.Deserialize<SessionLifecycle>(LifecycleJson) ?? new();
    private void SaveLifecycle(SessionLifecycle value) => LifecycleJson = JsonSerializer.Serialize(value);
    public void RecordStart(Guid actor, string name, DateTimeOffset now)
    {
        Start();
        SaveLifecycle(ReadLifecycle() with { StartedAtUtc = now.ToUniversalTime(), StartedBy = actor, StartedByName = name });
    }
    public void RecordEnd(bool cancel, string? reason, Guid actor, string name, DateTimeOffset now)
    {
        var normalized = NormalizeRequired(reason ?? "", "SESSION_REASON_REQUIRED", 1000);
        if (reason!.Trim().Length > 1000) throw new DomainException("SESSION_REASON_REQUIRED");
        if (cancel && Status == TrainingSessionStatus.Cancelled) return;
        if (cancel && ReadPerformances().Count != 0) throw new DomainException("SESSION_CANCEL_WITH_HISTORY");
        var wasRunning = Status == TrainingSessionStatus.InProgress;
        if (cancel) Cancel(); else Complete();
        var actual = now.ToUniversalTime();
        SaveLifecycle(ReadLifecycle() with { EndedAtUtc = actual, EndedBy = actor, EndedByName = name,
            Reason = normalized, OvertimeSeconds = wasRunning ? (long)Math.Max(0, (actual - EndsAtUtc).TotalSeconds) : null });
    }
    public void ReleaseParticipant(EnrollmentId enrollment, IReadOnlyCollection<EnrollmentId> eligible, Guid actor, string name, DateTimeOffset now)
    {
        if (Status is not (TrainingSessionStatus.Planned or TrainingSessionStatus.InProgress)) throw new DomainException("SESSION_LOCKED");
        if (!eligible.Contains(enrollment) || eligible.Count <= 1) throw new DomainException("SESSION_PARTICIPANTS_REQUIRED");
        if (ReadPerformances().Any(p => p.EnrollmentId == enrollment.Value || p.EnrollmentId == null))
            throw new DomainException("SESSION_PARTICIPANT_HISTORY");
        if (AudienceMode == SessionAudienceMode.WholeCohort)
        {
            AudienceMode = SessionAudienceMode.SelectedEnrollments;
            SetParticipants(AudienceMode, eligible.Where(x => x != enrollment));
        }
        else _participants.RemoveAll(p => p.EnrollmentId == enrollment);
        var lifecycle = ReadLifecycle();
        SaveLifecycle(lifecycle with { Releases = (lifecycle.Releases ?? []).Append(new SessionParticipantRelease(enrollment.Value, actor, name, now.ToUniversalTime())).ToArray() });
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }
    public string PerformancesJson { get; private set; } = "[]";
    public IReadOnlyCollection<SessionPerformance> ReadPerformances() =>
        JsonSerializer.Deserialize<SessionPerformance[]>(PerformancesJson) ?? [];

    public static readonly TimeSpan PerformanceLimit = TimeSpan.FromHours(3);

    // GETs remain side-effect free: expiration is deterministic even with no client connected.
    public IReadOnlyCollection<SessionPerformance> EffectivePerformances(DateTimeOffset now) =>
        ReadPerformances().Select(row => Expire(row, now)).ToArray();

    private static SessionPerformance Expire(SessionPerformance row, DateTimeOffset now) =>
        !row.EndedAtUtc.HasValue && now >= row.StartedAtUtc + PerformanceLimit
            ? row with { EndedAtUtc = row.StartedAtUtc + PerformanceLimit, EndedAutomatically = true }
            : row;

    public void ExpirePerformances(DateTimeOffset now)
    {
        var before = ReadPerformances().ToArray();
        var after = before.Select(row => Expire(row, now)).ToArray();
        if (!before.SequenceEqual(after)) SavePerformances(after);
    }

    public void BeginPerformance(Guid id, Guid? enrollmentId, string performerName, string kind,
        string theme, Guid? topicId, string? topicTitle, PerformanceCompetency[] competencies,
        Guid actorId, string actorName, DateTimeOffset now)
    {
        if (Status != TrainingSessionStatus.InProgress)
            throw new DomainException("PERFORMANCE_SESSION_NOT_RUNNING");
        ExpirePerformances(now);
        var rows = ReadPerformances();
        if (rows.Any(x => x.Id == id)) return;
        if (rows.Any(x => x.EndedAtUtc is null))
            throw new DomainException("PERFORMANCE_ALREADY_RUNNING");
        if (id == Guid.Empty || actorId == Guid.Empty || enrollmentId == Guid.Empty || rows.Count >= 500)
            throw new DomainException("PERFORMANCE_INVALID");
        if (Type == TrainingSessionType.Driving ? kind != "driving" : kind is not ("lecture" or "presentation" or "practice"))
            throw new DomainException("PERFORMANCE_KIND_INVALID");
        if ((kind == "lecture") != !enrollmentId.HasValue)
            throw new DomainException("PERFORMANCE_LEARNER_REQUIRED");
        if (enrollmentId.HasValue && (competencies.Length == 0 ||
            (AudienceMode == SessionAudienceMode.SelectedEnrollments && !Participants.Any(p => p.EnrollmentId.Value == enrollmentId.Value))))
            throw new DomainException("PERFORMANCE_LEARNER_REQUIRED");
        if (competencies.Length > 30 || competencies.Select(x => x.Id).Distinct().Count() != competencies.Length)
            throw new DomainException("PERFORMANCE_INVALID");
        SavePerformances(rows.Append(new SessionPerformance(id, enrollmentId, performerName, kind,
            NormalizeRequired(theme, "PERFORMANCE_THEME_REQUIRED", 300), topicId, topicTitle, competencies,
            actorId, actorName, now.ToUniversalTime(), null, null, null, [])).ToArray());
    }

    public void EndPerformance(Guid id, Guid actorId, DateTimeOffset now, string? observation, string? actorName = null)
    {
        ExpirePerformances(now);
        var rows = ReadPerformances().ToArray();
        var index = Array.FindIndex(rows, x => x.Id == id);
        if (index < 0) throw new DomainException("PERFORMANCE_NOT_FOUND");
        var row = rows[index];
        if (row.StartedBy != actorId) throw new DomainException("PERFORMANCE_STOP_OWNER_ONLY");
        if (row.EndedAtUtc.HasValue) return;
        if (Status != TrainingSessionStatus.InProgress || now < row.StartedAtUtc || actorId == Guid.Empty)
            throw new DomainException("PERFORMANCE_INVALID");
        rows[index] = row with { EndedAtUtc = now.ToUniversalTime(), EndedBy = actorId, EndedByName = NormalizeOptional(actorName, 200),
            Observation = NormalizeOptional(observation, 2000) };
        SavePerformances(rows);
    }

    public void AppendPerformanceAssessment(Guid id, PerformanceAssessment assessment)
    {
        var rows = ReadPerformances().ToArray();
        var index = Array.FindIndex(rows, x => x.Id == id);
        if (index < 0) throw new DomainException("PERFORMANCE_NOT_FOUND");
        var row = rows[index];
        if (row.Assessments.Any(x => x.Id == assessment.Id)) return;
        if (Status == TrainingSessionStatus.Cancelled || !row.EndedAtUtc.HasValue ||
            !row.EnrollmentId.HasValue || !row.Competencies.Any(x => x.Id == assessment.CompetencyId) ||
            !Enum.IsDefined(assessment.Level) || assessment.Level == CompetencyLevel.NotAssessed ||
            assessment.Id == Guid.Empty || assessment.EvaluatorId == Guid.Empty || row.Assessments.Length >= 100)
            throw new DomainException("PERFORMANCE_ASSESSMENT_INVALID");
        rows[index] = row with { Assessments = row.Assessments.Append(assessment with {
            Comment = NormalizeOptional(assessment.Comment, 2000),
            Positive = NormalizeOptional(assessment.Positive, 2000),
            Difficulty = NormalizeOptional(assessment.Difficulty, 2000),
            NextGoal = NormalizeOptional(assessment.NextGoal, 2000)
        }).ToArray() };
        SavePerformances(rows);
    }

    private void SavePerformances(SessionPerformance[] rows)
    {
        PerformancesJson = JsonSerializer.Serialize(rows);
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    public Guid[] WorkedCompetencyIds { get; private set; } = Array.Empty<Guid>();
    // A session records which competencies were worked, never an individual assessment.
    public void SetWorkedCompetencies(IEnumerable<Guid> ids)
    {
        if (Status is TrainingSessionStatus.Completed or TrainingSessionStatus.Cancelled)
            throw new DomainException("SESSION_LOCKED");
        WorkedCompetencyIds = ids.Distinct().ToArray();
        UpdatedAtUtc = DateTime.UtcNow;
    }
    public string? ExternalKey { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public long Version { get; private set; }
    public int PlannedMinutes => checked((int)(EndsAtUtc - StartsAtUtc).TotalMinutes);

    public static TrainingSession Create(Guid organizationId, Guid siteId, CohortId cohortId, TrainingSessionType type, TrainingSessionModality modality, string title, DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc, string timeZoneId, string? trainerAuthGateUserId = null, string? trainerDisplayName = null, string? location = null, string? objective = null, string? supports = null, string? comments = null, SessionAudienceMode audienceMode = SessionAudienceMode.WholeCohort, IEnumerable<EnrollmentId>? participantEnrollmentIds = null, string? externalKey = null)
    {
        var entity = new TrainingSession(TrainingSessionId.New(), organizationId, siteId, cohortId, type, modality, title, startsAtUtc, endsAtUtc, timeZoneId, trainerAuthGateUserId, trainerDisplayName, location, objective, supports, comments, audienceMode, participantEnrollmentIds, externalKey);
        entity.RaiseDomainEvent(new TrainingSessionCreatedDomainEvent(entity.Id, organizationId, siteId, cohortId));
        return entity;
    }

    public void Update(TrainingSessionType type, TrainingSessionModality modality, string title, DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc, string timeZoneId, string? trainerAuthGateUserId, string? trainerDisplayName, string? location, string? objective, string? supports, string? comments, SessionAudienceMode audienceMode, IEnumerable<EnrollmentId>? participantEnrollmentIds)
    {
        if (Status is TrainingSessionStatus.Completed or TrainingSessionStatus.Cancelled)
            throw new DomainException("SESSION_LOCKED");
        if (ReadPerformances().Count != 0)
            throw new DomainException("PERFORMANCE_SESSION_STRUCTURE_LOCKED");
        ValidatePeriod(startsAtUtc, endsAtUtc);
        Type = type;
        Modality = modality;
        Title = NormalizeRequired(title, "SESSION_TITLE_REQUIRED", 240);
        StartsAtUtc = startsAtUtc.ToUniversalTime();
        EndsAtUtc = endsAtUtc.ToUniversalTime();
        TimeZoneId = NormalizeRequired(timeZoneId, "SESSION_TIMEZONE_REQUIRED", 100);
        TrainerAuthGateUserId = NormalizeOptional(trainerAuthGateUserId, 200);
        TrainerDisplayName = NormalizeOptional(trainerDisplayName, 200);
        Location = NormalizeOptional(location, 240);
        Objective = NormalizeOptional(objective, 2000);
        Supports = NormalizeOptional(supports, 2000);
        Comments = NormalizeOptional(comments, 4000);
        AudienceMode = audienceMode;
        SetParticipants(audienceMode, participantEnrollmentIds);
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    public void SetAttendanceComment(string? comment)
    {
        if (Status == TrainingSessionStatus.Cancelled) throw new DomainException("SESSION_CANCELLED");
        Comments = NormalizeOptional(comment, 4000);
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    public void Start()
    {
        if (Status != TrainingSessionStatus.Planned)
            throw new DomainException("SESSION_CANNOT_START");
        Status = TrainingSessionStatus.InProgress;
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    public void Complete()
    {
        if (Status is TrainingSessionStatus.Cancelled or TrainingSessionStatus.Completed)
            throw new DomainException("SESSION_CANNOT_COMPLETE");
        if (ReadPerformances().Any(x => x.EndedAtUtc is null))
            throw new DomainException("PERFORMANCE_ALREADY_RUNNING");
        Status = TrainingSessionStatus.Completed;
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionUpdatedDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    public void Cancel()
    {
        if (Status == TrainingSessionStatus.Completed)
            throw new DomainException("SESSION_COMPLETED_LOCKED");
        if (Status == TrainingSessionStatus.Cancelled)
            return;
        if (ReadPerformances().Any(x => x.EndedAtUtc is null))
            throw new DomainException("PERFORMANCE_ALREADY_RUNNING");
        Status = TrainingSessionStatus.Cancelled;
        UpdatedAtUtc = DateTime.UtcNow;
        RaiseDomainEvent(new TrainingSessionCancelledDomainEvent(Id, OrganizationId, SiteId, CohortId));
    }

    private void SetParticipants(SessionAudienceMode audienceMode, IEnumerable<EnrollmentId>? participantEnrollmentIds)
    {
        _participants.Clear();
        if (audienceMode == SessionAudienceMode.WholeCohort)
            return;
        var ids = (participantEnrollmentIds ?? Array.Empty<EnrollmentId>()).Where(x => !x.IsEmpty).Distinct().ToArray();
        if (ids.Length == 0)
            throw new DomainException("SESSION_PARTICIPANTS_REQUIRED");
        foreach (var enrollmentId in ids)
            _participants.Add(new TrainingSessionParticipant(TrainingSessionParticipantId.New(), enrollmentId));
    }

    private static void ValidatePeriod(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
            throw new DomainException("SESSION_DATE_RANGE_INVALID");
        if ((end - start).TotalHours > 24)
            throw new DomainException("SESSION_DURATION_INVALID");
    }

    private static string NormalizeRequired(string value, string key, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException(key);
        var normalized = value.Trim();
        if (normalized.Length > max)
            throw new DomainException(key);
        return normalized;
    }

    private static string? NormalizeOptional(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var normalized = value.Trim();
        return normalized.Length <= max ? normalized : normalized[..max];
    }
}

public sealed record SessionLifecycle
{
    public DateTimeOffset? StartedAtUtc { get; init; }
    public Guid? StartedBy { get; init; }
    public string? StartedByName { get; init; }
    public DateTimeOffset? EndedAtUtc { get; init; }
    public Guid? EndedBy { get; init; }
    public string? EndedByName { get; init; }
    public string? Reason { get; init; }
    public long? OvertimeSeconds { get; init; }
    public SessionParticipantRelease[]? Releases { get; init; }
}
public sealed record SessionParticipantRelease(Guid EnrollmentId, Guid ActorId, string ActorName, DateTimeOffset AtUtc);
