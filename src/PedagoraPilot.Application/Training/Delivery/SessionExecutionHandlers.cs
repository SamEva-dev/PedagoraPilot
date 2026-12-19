using PedagoraPilot.Application.Abstractions.Audit;
using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Training.Delivery;

public sealed record ListExecutionSessionsQuery(CohortId CohortId) : IQuery<IReadOnlyCollection<ExecutionSessionChoice>>;
public sealed record GetSessionExecutionQuery(TrainingSessionId SessionId) : IQuery<SessionExecutionDto>;
public sealed record BeginSessionPerformanceCommand(TrainingSessionId SessionId, BeginPerformanceRequest Request) : ICommand<SessionExecutionDto>, ISerializableTransactionalRequest;
public sealed record EndSessionPerformanceCommand(TrainingSessionId SessionId, Guid PerformanceId, EndPerformanceRequest Request) : ICommand<SessionExecutionDto>, ISerializableTransactionalRequest;
public sealed record AssessSessionPerformanceCommand(TrainingSessionId SessionId, Guid PerformanceId, AssessPerformanceRequest Request) : ICommand<SessionExecutionDto>, ISerializableTransactionalRequest;
public sealed record GetLearnerPerformanceHistoryQuery(EnrollmentId EnrollmentId) : IQuery<IReadOnlyCollection<LearnerPerformanceHistoryDto>>;

// Separate scoped execution surface: active cohort trainers may operate a session
// without acquiring the right to edit another trainer's scheduled session.
public sealed class SessionExecutionHandlers(
    ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings,
    IEnrollmentRepository enrollments, ILearnerProfileRepository profiles, IPersonRepository people,
    IOrganizationMemberRepository members, ICohortTrainerAssignmentRepository assignments,
    IOrganizationRepository organizations, ICompetencyDefinitionRepository definitions,
    IPedagogicalTopicRepository topics, ILearnerCompetencyRecordRepository records, ICurrentUser current,
    IAttendanceSheetRepository attendance, ILearnerTopicProgressRepository topicProgress, AuditChangeCapture auditCapture, IDrivingEvaluationRepository drivingEvaluations)
    : IRequestHandler<ListExecutionSessionsQuery, IReadOnlyCollection<ExecutionSessionChoice>>,
      IRequestHandler<GetSessionExecutionQuery, SessionExecutionDto>,
      IRequestHandler<BeginSessionPerformanceCommand, SessionExecutionDto>,
      IRequestHandler<EndSessionPerformanceCommand, SessionExecutionDto>,
      IRequestHandler<AssessSessionPerformanceCommand, SessionExecutionDto>,
      IRequestHandler<GetLearnerPerformanceHistoryQuery, IReadOnlyCollection<LearnerPerformanceHistoryDto>>
{
    private bool Self => LearnerSelfAccess.Applies(current);
    private void EnsureTenant(Guid organizationId)
    {
        if (!current.IsAuthenticated || current.OrganizationId != organizationId ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Sessions.View))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    private async Task<Cohort> AuthorizedCohort(CohortId id, CancellationToken ct)
    {
        var cohort = await cohorts.GetByIdAsync(id, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        EnsureTenant(cohort.OrganizationId);
        await ContextualScope.EnsureCanViewCohortAsync(current, cohort, offerings, ct);
        if (!Self)
        {
            // Do not widen a view-only staff role through this new surface.
            if (!current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage))
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(current, members, assignments, organizations, cohort.OrganizationId, cohort.Id, ct);
        }
        return cohort;
    }

    private async Task<(TrainingSession Session, Cohort Cohort, EnrollmentId? Own)> Load(TrainingSessionId id, bool tracking, CancellationToken ct)
    {
        var session = await sessions.GetByIdAsync(id, tracking, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        EnsureTenant(session.OrganizationId);
        var cohort = await AuthorizedCohort(session.CohortId, ct);
        EnrollmentId? own = Self ? StudentSessionAccess.EnsureParticipant(session,
            await StudentSessionAccess.EnrollmentsAsync(current, profiles, people, enrollments, ct)) : null;
        if (session.Type == TrainingSessionType.Driving && !current.HasPermission(PedagoraPilotPermissionCodes.Driving.View))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return (session, cohort, own);
    }

    private async Task<bool> CanManage(TrainingSession session, Cohort cohort, CancellationToken ct, bool requireEnabledModule = true)
    {
        if (Self || !current.UserId.HasValue || !current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage))
            return false;
        if (session.Type == TrainingSessionType.Driving)
        {
            if (!current.HasPermission(PedagoraPilotPermissionCodes.Driving.Manage)) return false;
            if (requireEnabledModule)
            {
                var organization = await organizations.GetByIdAsync(session.OrganizationId, false, ct);
                if (organization is null || !organization.EnabledModules.Contains("driving", StringComparer.OrdinalIgnoreCase)) return false;
            }
        }
        try
        {
            await ContextualScope.EnsureCanManageCohortAsync(current, cohort, offerings, ct);
            await SessionExecutionAccess.EnsureCanExecuteAsync(session, current, members, assignments, ct);
            return true;
        }
        catch (ForbiddenApplicationException) { return false; }
    }

    private async Task EnsureManage(TrainingSession session, Cohort cohort, CancellationToken ct, bool requireEnabledModule = true)
    {
        if (!await CanManage(session, cohort, ct, requireEnabledModule))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    private static ExecutionSessionChoice Choice(TrainingSession s) => new(s.Id.Value, s.CohortId.Value, s.Title,
        TrainingDeliveryMapper.ToWire(s.Type), s.Status.ToString().ToLowerInvariant(), s.StartsAtUtc, s.EndsAtUtc) { TrainerDisplayName = s.TrainerDisplayName, StartedByName = s.ReadLifecycle().StartedByName,
            ActualStartedAtUtc = s.ReadLifecycle().StartedAtUtc, ActualEndedAtUtc = s.ReadLifecycle().EndedAtUtc,
            EndedByName = s.ReadLifecycle().EndedByName, LifecycleReason = s.ReadLifecycle().Reason,
            OvertimeSeconds = s.ReadLifecycle().OvertimeSeconds, HasActivePerformance = s.EffectivePerformances(DateTimeOffset.UtcNow).Any(p => p.EndedAtUtc is null) };
    private static string Level(CompetencyLevel level) => level switch {
        CompetencyLevel.Acquired => "acquired", CompetencyLevel.InProgress => "in_progress", CompetencyLevel.Rework => "rework", _ => "not_assessed"
    };
    private static SessionPerformanceDto Project(SessionPerformance p) => new(p.Id, p.EnrollmentId, p.PerformerName, p.Kind,
        p.Theme, p.TopicId, p.TopicTitle, p.Competencies.Select(c => new ExecutionCatalogChoice(c.Id,c.Code,c.Title)).ToArray(),
        p.StartedByName, p.StartedAtUtc, p.EndedAtUtc, p.Observation,
        p.Assessments.Select(a => new ExecutionAssessmentDto(a.Id,a.CompetencyId,Level(a.Level),a.Comment,a.EvaluatorName,a.EvaluatedAtUtc) { Positive = a.Positive, Difficulty = a.Difficulty, NextGoal = a.NextGoal }).ToArray())
        { EndedByName = p.EndedByName ?? p.EndedBy?.ToString("D"), EndedAutomatically = p.EndedAutomatically };

    public async Task<IReadOnlyCollection<ExecutionSessionChoice>> Handle(ListExecutionSessionsQuery r, CancellationToken ct)
    {
        var cohort = await AuthorizedCohort(r.CohortId, ct);
        var rows = await sessions.Query(false).Include(x => x.Participants)
            .Where(x => x.OrganizationId == cohort.OrganizationId && x.CohortId == cohort.Id)
            .OrderByDescending(x => x.StartsAtUtc).ToListAsync(ct);
        if (Self)
        {
            var own = await StudentSessionAccess.EnrollmentsAsync(current, profiles, people, enrollments, ct);
            rows = rows.Where(x => own.Any(e => StudentSessionAccess.IsParticipant(x, e))).ToList();
        }
        return rows.Where(x => x.Type != TrainingSessionType.Driving || current.HasPermission(PedagoraPilotPermissionCodes.Driving.View)).Select(s => Self ? Choice(s) with { LifecycleReason = null, HasActivePerformance = null } : Choice(s)).ToArray();
    }

    private async Task<CompetencyDefinition[]> Catalog(TrainingSession s, Cohort c, CancellationToken ct)
    {
        var all = await definitions.Query(false).Where(x => x.ReferentialVersionId == c.ReferentialVersionId && x.Active)
            .OrderBy(x => x.SortOrder).ToArrayAsync(ct);
        // Existing driving screen uses C1..C4 roots if present; for other curricula
        // use their configured referential. Explicit session competencies narrow the choices.
        var drivingRoots = all.Where(x => x.ParentId is null && new[] {"C1","C2","C3","C4"}.Contains(x.Code, StringComparer.OrdinalIgnoreCase)).Select(x => x.Id).ToHashSet();
        var worked = s.WorkedCompetencyIds.Select(x => new CompetencyDefinitionId(x)).ToHashSet();
        bool InTree(CompetencyDefinition d, HashSet<CompetencyDefinitionId> roots)
        {
            var visited = new HashSet<CompetencyDefinitionId>();
            while (visited.Add(d.Id))
            {
                if (roots.Contains(d.Id)) return true;
                var parent = all.FirstOrDefault(x => x.Id == d.ParentId);
                if (parent is null) return false;
                d = parent;
            }
            return false;
        }
        return all.Where(d => (s.Type != TrainingSessionType.Driving || drivingRoots.Count == 0 || InTree(d,drivingRoots))
            && (worked.Count == 0 || InTree(d,worked))
            && !all.Any(child => child.ParentId == d.Id)).ToArray();
    }

    private async Task<ExecutionLearnerChoice[]> Roster(TrainingSession s, CancellationToken ct)
    {
        var ids = await GetAttendanceSheetQueryHandler.ResolveEligibleEnrollmentIdsAsync(s, enrollments, ct);
        var rows = await enrollments.Query(false).Where(x => ids.Contains(x.Id) && x.OrganizationId == s.OrganizationId)
            .Join(profiles.Query(false), e => e.LearnerProfileId, p => p.Id, (e,p) => new { e,p })
            .Join(people.Query(false), x => x.p.PersonId, person => person.Id, (x,person) => new { x.e,person })
            .OrderBy(x => x.person.LastName).ThenBy(x => x.person.FirstName).ToListAsync(ct);
        // The attendance resolver has already restricted the roster to active enrollments
        // in this organization, cohort and selected audience. Do not apply student
        // historical-access dates a second time to the staff execution roster.
        return rows.Select(x => new ExecutionLearnerChoice(x.e.Id.Value, $"{x.person.FirstName} {x.person.LastName}".Trim())).ToArray();
    }

    private async Task<SessionExecutionDto> Detail(TrainingSession s, Cohort c, EnrollmentId? own, CancellationToken ct)
    {
        var canManage = await CanManage(s,c,ct);
        // Stop an already running timer even if the driving module was disabled meanwhile.
        var running = s.EffectivePerformances(DateTimeOffset.UtcNow).FirstOrDefault(p => p.EndedAtUtc is null);
        var canStop = running is not null && running.StartedBy == current.UserId &&
            (canManage || await CanManage(s,c,ct,requireEnabledModule:false));
        var canEvaluate = canManage && current.HasPermission(PedagoraPilotPermissionCodes.Skills.Evaluate);
        var performances = s.EffectivePerformances(DateTimeOffset.UtcNow).Where(p => !own.HasValue || p.EnrollmentId == own.Value.Value ||
            p.Kind == "lecture" && p.EnrollmentId is null).Select(p => own.HasValue && p.EnrollmentId is null ? Project(p) with { Observation = null } : Project(p)).ToArray();
        var catalog = canManage ? (await Catalog(s,c,ct)).Select(d => new ExecutionCatalogChoice(d.Id.Value,d.Code,d.Title)).ToArray() : [];
        var topicRows = canManage && s.Type != TrainingSessionType.Driving
            ? await topics.Query(false).Where(x => x.ReferentialVersionId == c.ReferentialVersionId && x.Active)
                .OrderBy(x=>x.Number).ThenBy(x=>x.Code).ToArrayAsync(ct) : [];
        return new SessionExecutionDto(own.HasValue ? Choice(s) with { LifecycleReason = null, HasActivePerformance = null } : Choice(s), canManage, canEvaluate, canStop,
            canManage ? await Roster(s,ct) : [], catalog,
            topicRows.Select(x=>new ExecutionCatalogChoice(x.Id.Value,x.Code,x.Title)).ToArray(),
            performances, DateTimeOffset.UtcNow)
            { CanOpenAttendance = canManage && SessionExecutionAccess.CanOpenAttendance(s,current),
              CanEndLifecycle = canManage && await SessionExecutionAccess.CanEndLifecycleAsync(s,current,members,organizations,ct) };
    }

    public async Task<SessionExecutionDto> Handle(GetSessionExecutionQuery r, CancellationToken ct)
    {
        var (s,c,own) = await Load(r.SessionId,false,ct);
        return await Detail(s,c,own,ct);
    }

    public async Task<SessionExecutionDto> Handle(BeginSessionPerformanceCommand r, CancellationToken ct)
    {
        var (s,c,_) = await Load(r.SessionId,true,ct);
        await EnsureManage(s,c,ct);
        var request = r.Request;
        s.ExpirePerformances(DateTimeOffset.UtcNow);
        if (s.ReadPerformances().Any(p=>p.Id==request.PerformanceId)) return await Detail(s,c,null,ct);
        var ids = request.CompetencyIds?.Distinct().ToArray() ?? [];
        if (ids.Length > 30 || ids.Any(x=>x==Guid.Empty) || request.PerformanceId==Guid.Empty)
            throw new ValidationApplicationException("PERFORMANCE_INVALID");
        var selected = (await Catalog(s,c,ct)).Where(x=>ids.Contains(x.Id.Value)).ToArray();
        if (selected.Length != ids.Length) throw new ConflictApplicationException("SESSION_COMPETENCY_REFERENTIAL_MISMATCH");
        var actor = current.UserId!.Value;
        var actorName = current.DisplayName ?? current.Email ?? actor.ToString("D");
        var performer = actorName;
        if (request.EnrollmentId.HasValue)
        {
            var learner = (await Roster(s,ct)).SingleOrDefault(x=>x.Id==request.EnrollmentId.Value);
            if (learner is null) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            performer = learner.Name;
        }
        string? topicTitle = null;
        if (request.TopicId.HasValue)
        {
            if (s.Type==TrainingSessionType.Driving) throw new ValidationApplicationException("PERFORMANCE_KIND_INVALID");
            var topic = await topics.GetByIdAsync(new PedagogicalTopicId(request.TopicId.Value),false,ct);
            if (topic is null || topic.ReferentialVersionId != c.ReferentialVersionId || !topic.Active)
                throw new ConflictApplicationException("PERFORMANCE_TOPIC_INVALID");
            topicTitle = topic.Title;
        }
        var now = DateTimeOffset.UtcNow;
        TrainingSessionScheduleGuard.EnsureStartWindow(s, now);
        if (s.Status == TrainingSessionStatus.Planned)
            await TrainingSessionScheduleGuard.EnsureActiveSessionAvailableAsync(sessions, enrollments, s, ct, current.HasPermission(PedagoraPilotPermissionCodes.Driving.View));
        await TrainingSessionScheduleGuard.EnsurePerformanceAvailableAsync(sessions, enrollments, s, request.EnrollmentId, actor, now, ct, current.HasPermission(PedagoraPilotPermissionCodes.Driving.View));
        // Both lifecycle and timer changes commit in the same serializable command.
        if (s.Status == TrainingSessionStatus.Planned) s.RecordStart(actor, actorName, now);
        s.BeginPerformance(request.PerformanceId, request.EnrollmentId, performer, request.Kind, request.Theme,
            request.TopicId, topicTitle, selected.Select(x=>new PerformanceCompetency(x.Id.Value,x.Code,x.Title)).ToArray(),
            actor, actorName, now);
        return await Detail(s,c,null,ct);
    }

    private static int PresentationMinutes(SessionPerformance p) =>
        Math.Clamp((int)Math.Ceiling((p.EndedAtUtc!.Value - p.StartedAtUtc).TotalMinutes), 1, 180);

    private async Task<LearnerTopicProgress> TopicRecord(TrainingSession s, SessionPerformance p, CancellationToken ct)
    {
        var enrollment = new EnrollmentId(p.EnrollmentId!.Value);
        var topicId = new PedagogicalTopicId(p.TopicId!.Value);
        var row = await topicProgress.FindAsync(enrollment, topicId, true, ct);
        if (row is null)
        {
            row = LearnerTopicProgress.Create(s.OrganizationId, enrollment, topicId);
            await topicProgress.AddAsync(row, ct);
        }
        return row;
    }

    private async Task SynchronizePresentation(TrainingSession s, SessionPerformance p,
        EndSessionPerformanceCommand command, CancellationToken ct)
    {
        if (p.Kind != "presentation" || !p.EnrollmentId.HasValue || !p.EndedAtUtc.HasValue || p.EndedAutomatically)
            return;
        var enrollment = new EnrollmentId(p.EnrollmentId.Value);
        var eligible = await GetAttendanceSheetQueryHandler.ResolveEligibleEnrollmentIdsAsync(s, enrollments, ct);
        if (!eligible.Contains(enrollment)) return;

        var minutes = PresentationMinutes(p);
        var sheet = await attendance.GetBySessionIdAsync(s.Id, true, ct);
        if (sheet is null)
        {
            sheet = AttendanceSheet.Create(s.OrganizationId,s.Id,s.CohortId,s.PlannedMinutes,eligible);
            await attendance.AddAsync(sheet,ct);
        }
        else sheet.SynchronizeEnrollments(eligible);

        // Only a pending attendance entry can be inferred from a finished presentation.
        // Never overwrite a trainer's existing attendance or credit the full planned duration.
        var entry = sheet.Entries.Single(x => x.EnrollmentId == enrollment);
        if (entry.Status == AttendanceStatus.Pending)
        {
            var before = AuditChangeCapture.Attendance(sheet, [enrollment.Value]);
            sheet.Record(enrollment, AttendanceStatus.Present, null, null,
                Math.Min(minutes,sheet.ExpectedMinutes), false, entry.Comment);
            sheet.MarkRecorded();
            auditCapture.Record(command,before,AuditChangeCapture.Attendance(sheet,[enrollment.Value]),null);
        }
        if (p.TopicId.HasValue)
        {
            var row = await TopicRecord(s,p,ct);
            var presentationDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.EndedAtUtc.Value,
                TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId)).DateTime);
            row.RecordPresentation(presentationDate,minutes,p.EndedByName ?? p.StartedByName);
        }
    }

    private async Task<bool> IsLatestPresentation(TrainingSession s, SessionPerformance p, CancellationToken ct)
    {
        var other = await sessions.Query(false).Where(x => x.OrganizationId == s.OrganizationId &&
            x.CohortId == s.CohortId && x.Id != s.Id).ToListAsync(ct);
        return !other.Append(s).SelectMany(x => x.ReadPerformances())
            .Any(x => x.Id != p.Id && x.Kind == "presentation" && x.EnrollmentId == p.EnrollmentId &&
                x.TopicId == p.TopicId && x.EndedAtUtc.HasValue && !x.EndedAutomatically &&
                x.EndedAtUtc.Value > p.EndedAtUtc!.Value);
    }

    public async Task<SessionExecutionDto> Handle(EndSessionPerformanceCommand r, CancellationToken ct)
    {
        var (s,c,_) = await Load(r.SessionId,true,ct);
        await EnsureManage(s,c,ct,requireEnabledModule:false);
        var performance = s.ReadPerformances().SingleOrDefault(p=>p.Id==r.PerformanceId)
            ?? throw new NotFoundApplicationException("PERFORMANCE_NOT_FOUND");
        if (performance.StartedBy != current.UserId)
            throw new ForbiddenApplicationException("PERFORMANCE_STOP_OWNER_ONLY");
        var alreadyEnded = performance.EndedAtUtc.HasValue;
        s.EndPerformance(r.PerformanceId,current.UserId!.Value,DateTimeOffset.UtcNow,r.Request.Observation,
            current.DisplayName ?? current.Email ?? current.UserId!.Value.ToString("D"));
        if (!alreadyEnded)
            await SynchronizePresentation(s,s.ReadPerformances().Single(p=>p.Id==r.PerformanceId),r,ct);
        return await Detail(s,c,null,ct);
    }

    public async Task<SessionExecutionDto> Handle(AssessSessionPerformanceCommand r, CancellationToken ct)
    {
        var (s,c,_) = await Load(r.SessionId,true,ct);
        await EnsureManage(s,c,ct);
        if (!current.HasPermission(PedagoraPilotPermissionCodes.Skills.Evaluate))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        s.ExpirePerformances(DateTimeOffset.UtcNow);
        var p = s.ReadPerformances().SingleOrDefault(x=>x.Id==r.PerformanceId)
            ?? throw new NotFoundApplicationException("PERFORMANCE_NOT_FOUND");
        if (p.Assessments.Any(x=>x.Id==r.Request.AssessmentId)) return await Detail(s,c,null,ct);
        if (!p.EnrollmentId.HasValue || !p.Competencies.Any(x=>x.Id==r.Request.CompetencyId))
            throw new ValidationApplicationException("PERFORMANCE_ASSESSMENT_INVALID");
        var e = await enrollments.GetByIdAsync(new EnrollmentId(p.EnrollmentId.Value),false,ct);
        if (e is null || e.OrganizationId!=s.OrganizationId || e.CohortId!=s.CohortId || e.Status!=EnrollmentStatus.Active)
            throw new ConflictApplicationException("PERFORMANCE_LEARNER_REQUIRED");
        var definition = await definitions.GetByIdAsync(new CompetencyDefinitionId(r.Request.CompetencyId),false,ct);
        if (definition is null || !definition.Active || definition.ReferentialVersionId!=c.ReferentialVersionId)
            throw new ConflictApplicationException("SESSION_COMPETENCY_REFERENTIAL_MISMATCH");
        var level = r.Request.Level switch { "rework" => CompetencyLevel.Rework, "in_progress" => CompetencyLevel.InProgress,
            "acquired" => CompetencyLevel.Acquired, _ => throw new ValidationApplicationException("PERFORMANCE_ASSESSMENT_INVALID") };
        var now = DateTimeOffset.UtcNow;
        var actor = current.UserId!.Value;
        var name = current.DisplayName ?? current.Email ?? actor.ToString("D");
        var driving = p.Kind == "driving" && s.Type == TrainingSessionType.Driving;
        if (!driving && (r.Request.Positive is not null || r.Request.Difficulty is not null || r.Request.NextGoal is not null))
            throw new ValidationApplicationException("PERFORMANCE_ASSESSMENT_INVALID");
        s.AppendPerformanceAssessment(p.Id, new PerformanceAssessment(r.Request.AssessmentId,definition.Id.Value,level,r.Request.Comment,actor,name,now)
        {
            Positive = r.Request.Positive, Difficulty = r.Request.Difficulty, NextGoal = r.Request.NextGoal
        });
        if (driving)
        {
            // Same assessment identity, same transaction. The existing individual
            // driving record remains the source for signature requests and reports.
            var feedback = s.ReadPerformances().Single(x => x.Id == p.Id).Assessments.Single(x => x.Id == r.Request.AssessmentId);
            var observation = string.Join("\n", new[] { p.Observation, feedback.Comment }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var evaluation = DrivingEvaluation.Create(s.OrganizationId, e.Id, definition.Id, s.Id,
                now, actor.ToString("D"), name, $"{p.Theme} — {definition.Code}", feedback.Positive, feedback.Difficulty,
                feedback.NextGoal, observation, [(definition.Code, definition.Title, level)],
                new DrivingEvaluationId(feedback.Id));
            await drivingEvaluations.AddAsync(evaluation, ct);
        }
        var record = await records.FindAsync(e.Id,definition.Id,true,ct);
        var before = AuditChangeCapture.Competency(record);
        if (record is null)
        {
            record = LearnerCompetencyRecord.Create(s.OrganizationId,e.Id,definition.Id);
            await records.AddAsync(record,ct);
        }
        record.Evaluate(level,null,r.Request.Comment,actor,name,now);
        auditCapture.Record(r,before,AuditChangeCapture.Competency(record),null);

        var updated = s.ReadPerformances().Single(x=>x.Id==p.Id);
        if (updated.Kind == "presentation" && updated.TopicId.HasValue && !updated.EndedAutomatically &&
            await IsLatestPresentation(s,updated,ct))
        {
            var row = await TopicRecord(s,updated,ct);
            if (!row.PresentationDate.HasValue)
                row.RecordPresentation(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(updated.EndedAtUtc!.Value,
                    TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId)).DateTime),PresentationMinutes(updated),updated.EndedByName ?? updated.StartedByName);
            var latest = updated.Assessments.GroupBy(x=>x.CompetencyId)
                .ToDictionary(g=>g.Key,g=>g.Last().Level);
            var status = latest.Values.Any(x=>x==CompetencyLevel.Rework) ? TopicProgressStatus.Rework :
                updated.Competencies.All(x=>latest.TryGetValue(x.Id,out var value) && value==CompetencyLevel.Acquired)
                    ? TopicProgressStatus.Validated : TopicProgressStatus.Presented;
            row.ApplyPresentationAssessment(status,name);
        }
        return await Detail(s,c,null,ct);
    }

    public async Task<IReadOnlyCollection<LearnerPerformanceHistoryDto>> Handle(GetLearnerPerformanceHistoryQuery r, CancellationToken ct)
    {
        var e = await enrollments.GetByIdAsync(r.EnrollmentId,false,ct) ?? throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
        EnsureTenant(e.OrganizationId);
        await AuthorizedCohort(e.CohortId,ct);
        if (Self && !(await StudentSessionAccess.EnrollmentsAsync(current,profiles,people,enrollments,ct)).Any(x=>x.Id==e.Id))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var rows = await sessions.Query(false).Include(x=>x.Participants)
            .Where(x=>x.OrganizationId==e.OrganizationId && x.CohortId==e.CohortId).ToListAsync(ct);
        return rows.Where(s => (s.Type!=TrainingSessionType.Driving || current.HasPermission(PedagoraPilotPermissionCodes.Driving.View)) &&
                (!Self || StudentSessionAccess.IsParticipant(s,e)))
            .SelectMany(s=>s.EffectivePerformances(DateTimeOffset.UtcNow).Where(p=>p.EnrollmentId==e.Id.Value).Select(p=>new LearnerPerformanceHistoryDto(Self ? Choice(s) with { LifecycleReason = null, HasActivePerformance = null } : Choice(s),Project(p))))
            .OrderByDescending(x=>x.Performance.StartedAtUtc).ToArray();
    }
}
