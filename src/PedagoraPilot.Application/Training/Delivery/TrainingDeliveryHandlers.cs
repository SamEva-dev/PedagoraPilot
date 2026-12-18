using PedagoraPilot.Application.Abstractions.Audit;
using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Mapping;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;

namespace PedagoraPilot.Application.Training.Delivery;
internal static class TrainingDeliveryMapper
{
    public static TrainingSessionDto ToDto(TrainingSession entity, int expectedLearners, int presentLearners, IObjectMapper mapper)
    {
        var model = mapper.Map<TrainingSession, TrainingSessionReadModel>(entity);
        var lifecycle = entity.ReadLifecycle();
        var active = entity.Status == TrainingSessionStatus.InProgress ? entity.EffectivePerformances(DateTimeOffset.UtcNow).FirstOrDefault(p => p.EndedAtUtc is null) : null;
        return new TrainingSessionDto(model.Id.Value, model.OrganizationId, model.SiteId, model.CohortId.Value, ToWire(model.Type), ToWire(model.Modality), model.Title, model.StartsAtUtc, model.EndsAtUtc, model.TimeZoneId, model.TrainerAuthGateUserId, model.TrainerDisplayName, model.Location, model.Objective, model.Supports, model.Comments, model.Status.ToString().ToLowerInvariant(), ToWire(model.AudienceMode), entity.Participants.Select(x => x.EnrollmentId.Value).ToArray(), model.PlannedMinutes, expectedLearners, presentLearners, model.ExternalKey, entity.WorkedCompetencyIds) {
            HasActivePerformance = active is not null,
            ActivePerformanceUntilUtc = active?.StartedAtUtc + TrainingSession.PerformanceLimit,
            ActualEndedAtUtc = lifecycle.EndedAtUtc, OvertimeSeconds = lifecycle.OvertimeSeconds, LifecycleReason = lifecycle.Reason
        };
    }

    public static string ToWire(TrainingSessionType value) => value switch
    {
        TrainingSessionType.Classroom => "classroom",
        TrainingSessionType.Distance => "distance",
        TrainingSessionType.Driving => "driving",
        TrainingSessionType.Evaluation => "evaluation",
        TrainingSessionType.Internship => "internship",
        TrainingSessionType.Presentation => "presentation",
        TrainingSessionType.Catchup => "catchup",
        TrainingSessionType.Sensitization => "sensitization",
        _ => "event"
    };
    public static string ToWire(TrainingSessionModality value) => value switch
    {
        TrainingSessionModality.RemoteLive => "remote-live",
        TrainingSessionModality.RemoteAsync => "remote-async",
        TrainingSessionModality.Practical => "practical",
        _ => "onsite"
    };
    public static TrainingSessionType ParseType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "classroom" => TrainingSessionType.Classroom,
        "distance" => TrainingSessionType.Distance,
        "driving" => TrainingSessionType.Driving,
        "evaluation" => TrainingSessionType.Evaluation,
        "internship" => TrainingSessionType.Internship,
        "presentation" => TrainingSessionType.Presentation,
        "catchup" => TrainingSessionType.Catchup,
        "sensitization" => TrainingSessionType.Sensitization,
        "event" => TrainingSessionType.Event,
        _ => throw new ValidationApplicationException(ErrorKeys.SessionTypeInvalid)};
    public static TrainingSessionModality ParseModality(string value) => value.Trim().ToLowerInvariant() switch
    {
        "onsite" => TrainingSessionModality.Onsite,
        "remote-live" => TrainingSessionModality.RemoteLive,
        "remote-async" => TrainingSessionModality.RemoteAsync,
        "practical" => TrainingSessionModality.Practical,
        _ => throw new ValidationApplicationException(ErrorKeys.SessionModalityInvalid)};
    public static string ToWire(SessionAudienceMode value) => value switch
    {
        SessionAudienceMode.SelectedEnrollments => "selected-enrollments",
        _ => "whole-cohort"
    };
    public static SessionAudienceMode ParseAudienceMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "whole-cohort" => SessionAudienceMode.WholeCohort,
        "selected-enrollments" => SessionAudienceMode.SelectedEnrollments,
        _ => throw new ValidationApplicationException(ErrorKeys.SessionAudienceModeInvalid)};
    public static AttendanceStatus ParseAttendanceStatus(string value) => value.Trim().ToLowerInvariant() switch
    {
        "present" => AttendanceStatus.Present,
        "late" => AttendanceStatus.Late,
        "absent" => AttendanceStatus.Absent,
        "excused" => AttendanceStatus.Excused,
        _ => throw new ValidationApplicationException(ErrorKeys.AttendanceStatusInvalid)};
}

public sealed class CreateTrainingSessionCommandHandler(ICohortRepository cohorts, IProgramOfferingRepository offerings, IEnrollmentRepository enrollments, ITrainingSessionRepository sessions, IOrganizationMemberRepository members, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationRepository organizations, ICurrentUser currentUser, IObjectMapper mapper, ICompetencyDefinitionRepository? competencyDefinitions = null) : IRequestHandler<CreateTrainingSessionCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(CreateTrainingSessionCommand request, CancellationToken ct)
    {
        var cohort = await cohorts.GetByIdAsync(request.CohortId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        EnsureOrganizationScope(cohort.OrganizationId, currentUser);
        await ContextualScope.EnsureCanManageCohortAsync(currentUser, cohort, offerings, ct);
        await EnsureTrainerAssignmentAsync(currentUser, members, trainerAssignments, organizations, cohort.OrganizationId, cohort.Id, ct);
        if (cohort.Status is CohortStatus.Completed or CohortStatus.Cancelled)
            throw new ConflictApplicationException(ErrorKeys.CohortClosed);
        var audienceMode = TrainingDeliveryMapper.ParseAudienceMode(request.AudienceMode);
        var participantIds = (request.ParticipantEnrollmentIds ?? Array.Empty<Guid>()).Select(x => new EnrollmentId(x)).ToArray();
        await ValidateParticipantsAsync(cohort.Id, audienceMode, participantIds, enrollments, ct);
        var trainer = await VerifiedTrainerAsync(currentUser, request.TrainerAuthGateUserId, request.TrainerDisplayName, members, cohort.OrganizationId, PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Sessions.AssignTrainer, ct);
        TrainingSessionScheduleGuard.EnsureCreationWindow(request.StartsAtUtc, request.EndsAtUtc, DateTimeOffset.UtcNow);
        await TrainingSessionScheduleGuard.EnsureParticipantsAvailableAsync(sessions, enrollments, cohort.OrganizationId, cohort.Id, audienceMode, participantIds, request.StartsAtUtc, request.EndsAtUtc, null, ct, currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Driving.View));
        await TrainingSessionScheduleGuard.EnsureTrainerAvailableAsync(sessions, cohort.OrganizationId, trainer.Id, request.StartsAtUtc, request.EndsAtUtc, null, ct);
        var entity = TrainingSession.Create(cohort.OrganizationId, cohort.SiteId, cohort.Id, TrainingDeliveryMapper.ParseType(request.Type), TrainingDeliveryMapper.ParseModality(request.Modality), request.Title, request.StartsAtUtc, request.EndsAtUtc, request.TimeZoneId, trainer.Id, trainer.Name, request.Location, request.Objective, request.Supports, request.Comments, audienceMode, participantIds, request.ExternalKey);
        await ValidateWorkedCompetenciesAsync(cohort.ReferentialVersionId, request.WorkedCompetencyIds, competencyDefinitions, ct);
        if (request.WorkedCompetencyIds is not null) entity.SetWorkedCompetencies(request.WorkedCompetencyIds);
        await sessions.AddAsync(entity, ct);
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(cohort.Id, ct);
        return TrainingDeliveryMapper.ToDto(entity, expected, 0, mapper);
    }

    internal static async Task ValidateWorkedCompetenciesAsync(Guid versionId, IReadOnlyCollection<Guid>? ids, ICompetencyDefinitionRepository? definitions, CancellationToken ct)
    {
        if (ids is null || ids.Count == 0) return;
        if (definitions is null || ids.Count > 200 || ids.Any(id => id == Guid.Empty))
            throw new ValidationApplicationException("SESSION_COMPETENCIES_INVALID");
        var keys = ids.Distinct().Select(id => new CompetencyDefinitionId(id)).ToArray();
        var count = await definitions.Query(false).CountAsync(x =>
            x.Active && x.ReferentialVersionId == versionId && keys.Contains(x.Id), ct);
        if (count != keys.Length) throw new ConflictApplicationException("SESSION_COMPETENCY_REFERENTIAL_MISMATCH");
    }

    // Validate the CURRENT organization's persisted role profiles. JWT role strings are not
    // authoritative for an assignment: they can be absent or stale after a role change.
    // Supervisors and secretariat keep their explicitly granted session-management rights.
    internal static async Task EnsureTrainerAssignmentAsync(
        ICurrentUser current, IOrganizationMemberRepository members,
        ICohortTrainerAssignmentRepository assignments, IOrganizationRepository organizations,
        Guid organizationId, CohortId cohortId, CancellationToken ct)
    {
        if (!current.UserId.HasValue)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        var roles = await members.GetRoleCodesAsync(organizationId, current.UserId.Value, ct);
        var privileged = roles.Any(role => role is
            "PedagoraPilot.OrganizationAdministrator" or
            "PedagoraPilot.OrganizationDirection" or
            "PedagoraPilot.SiteDirection" or
            "PedagoraPilot.PedagogicalManager" or
            "PedagoraPilot.Secretariat") || current.IsPlatformAdministrator;
        if (privileged) return;

        // Register creates a personal organization whose owner may not have a
        // materialized Direction role profile yet. Ownership is verified from the
        // current tenant's persisted aggregate, never inferred from a JWT or email.
        // The controller and contextual scope still enforce Sessions.Manage.
        var ownsCurrentOrganization = await organizations.Query(false)
            .AnyAsync(org => org.Id == organizationId
                && org.OwnerUserId == current.UserId.Value
                && org.Status == PedagoraPilot.Domain.Organizations.OrganizationStatus.Active, ct);
        if (ownsCurrentOrganization) return;

        // A standalone trainer must have a current assignment to this specific cohort.
        // Do not silently bypass this rule when the JWT omits the role claim.
        var trainer = roles.Contains("PedagoraPilot.Trainer") ||
            current.Roles.Any(role => role.Equals("PedagoraPilot.Trainer", StringComparison.OrdinalIgnoreCase)
                || role.Equals("Trainer", StringComparison.OrdinalIgnoreCase));
        if (!trainer)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        var assignment = await assignments.GetByUserAndCohortAsync(
            organizationId, current.UserId.Value, cohortId, false, ct);
        if (assignment?.IsActive != true)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    internal static async Task ValidateParticipantsAsync(CohortId cohortId, SessionAudienceMode audienceMode, IReadOnlyCollection<EnrollmentId> participantIds, IEnrollmentRepository enrollments, CancellationToken ct)
    {
        if (audienceMode == SessionAudienceMode.WholeCohort)
            return;
        if (participantIds.Count == 0)
            throw new ValidationApplicationException(ErrorKeys.SessionParticipantsRequired);
        var validCount = await enrollments.Query(false).CountAsync(x => participantIds.Contains(x.Id) && x.CohortId == cohortId && x.Status == EnrollmentStatus.Active, ct);
        if (validCount != participantIds.Distinct().Count())
            throw new ConflictApplicationException(ErrorKeys.SessionParticipantCohortMismatch);
    }

    internal static void EnsureOrganizationScope(Guid organizationId, ICurrentUser currentUser)
    {
        TenantScope.Ensure(currentUser, organizationId);
    }
    internal static async Task<(string? Id, string? Name)> VerifiedTrainerAsync(
        ICurrentUser current,
        string? requestedId,
        string? requestedName,
        IOrganizationMemberRepository members,
        Guid organizationId,
        string assignPermission,
        CancellationToken ct)
    {
        var ownId = current.UserId?.ToString("D");
        var normalizedRequestedId = string.IsNullOrWhiteSpace(requestedId) ? ownId : requestedId.Trim();

        if (!current.HasPermission(assignPermission))
        {
            if (!string.Equals(normalizedRequestedId, ownId, StringComparison.OrdinalIgnoreCase))
                throw new ValidationApplicationException(ErrorKeys.SessionTrainerIdentityInvalid);
            return (ownId, current.DisplayName ?? current.Email ?? ownId);
        }

        if (string.IsNullOrWhiteSpace(normalizedRequestedId))
            return (null, string.IsNullOrWhiteSpace(requestedName) ? null : requestedName.Trim());

        if (!Guid.TryParse(normalizedRequestedId, out var trainerUserId))
            throw new ValidationApplicationException(ErrorKeys.SessionTrainerIdentityInvalid);

        var directory = await members.GetTrainerDirectoryAsync(organizationId, ct);
        var trainer = directory.FirstOrDefault(x => x.AuthGateUserId == trainerUserId);
        if (trainer is null)
            throw new ValidationApplicationException(ErrorKeys.SessionTrainerIdentityInvalid);

        return (trainer.AuthGateUserId.ToString("D"), trainer.DisplayName);
    }

    internal static void EnsureTrainerCanView(TrainingSession session, ICurrentUser current)
    {
        if (current.Roles.Contains("PedagoraPilot.Trainer")
            && !current.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Sessions.ViewOthers)
            && !string.IsNullOrWhiteSpace(session.TrainerAuthGateUserId)
            && !string.Equals(session.TrainerAuthGateUserId, current.UserId?.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    internal static void EnsureTrainerCanManage(TrainingSession session, ICurrentUser current)
    {
        if (current.Roles.Contains("PedagoraPilot.Trainer")
            && !current.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Sessions.AssignTrainer)
            && !string.IsNullOrWhiteSpace(session.TrainerAuthGateUserId)
            && !string.Equals(session.TrainerAuthGateUserId, current.UserId?.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }
}

public sealed class UpdateTrainingSessionCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, IOrganizationMemberRepository members, ICurrentUser currentUser, IObjectMapper mapper, IEnrollmentRepository enrollments, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationRepository organizations, ICompetencyDefinitionRepository? competencyDefinitions = null) : IRequestHandler<UpdateTrainingSessionCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(UpdateTrainingSessionCommand request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
        CreateTrainingSessionCommandHandler.EnsureTrainerCanManage(entity, currentUser);
        await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(currentUser, members, trainerAssignments, organizations, entity.OrganizationId, entity.CohortId, ct);
        var audienceMode = TrainingDeliveryMapper.ParseAudienceMode(request.AudienceMode);
        var participantIds = (request.ParticipantEnrollmentIds ?? Array.Empty<Guid>()).Select(x => new EnrollmentId(x)).ToArray();
        await CreateTrainingSessionCommandHandler.ValidateParticipantsAsync(entity.CohortId, audienceMode, participantIds, enrollments, ct);
        var trainer = await CreateTrainingSessionCommandHandler.VerifiedTrainerAsync(currentUser, request.TrainerAuthGateUserId, request.TrainerDisplayName, members, entity.OrganizationId, PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Sessions.AssignTrainer, ct);
        if (request.StartsAtUtc != entity.StartsAtUtc || request.EndsAtUtc != entity.EndsAtUtc)
            TrainingSessionScheduleGuard.EnsureCreationWindow(request.StartsAtUtc, request.EndsAtUtc, DateTimeOffset.UtcNow);
        await TrainingSessionScheduleGuard.EnsureParticipantsAvailableAsync(sessions, enrollments, entity.OrganizationId, entity.CohortId, audienceMode, participantIds, request.StartsAtUtc, request.EndsAtUtc, entity.Id, ct, currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Driving.View));
        await TrainingSessionScheduleGuard.EnsureTrainerAvailableAsync(sessions, entity.OrganizationId, trainer.Id, request.StartsAtUtc, request.EndsAtUtc, entity.Id, ct);
        if (request.WorkedCompetencyIds is not null)
        {
            var cohort = await cohorts.GetByIdAsync(entity.CohortId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
            await CreateTrainingSessionCommandHandler.ValidateWorkedCompetenciesAsync(cohort.ReferentialVersionId, request.WorkedCompetencyIds, competencyDefinitions, ct);
        }
        entity.Update(TrainingDeliveryMapper.ParseType(request.Type), TrainingDeliveryMapper.ParseModality(request.Modality), request.Title, request.StartsAtUtc, request.EndsAtUtc, request.TimeZoneId, trainer.Id, trainer.Name, request.Location, request.Objective, request.Supports, request.Comments, audienceMode, participantIds);
        if (request.WorkedCompetencyIds is not null) entity.SetWorkedCompetencies(request.WorkedCompetencyIds);
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(entity.CohortId, ct);
        return TrainingDeliveryMapper.ToDto(entity, expected, 0, mapper);
    }
}

public sealed class CancelTrainingSessionCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser currentUser, IObjectMapper mapper, IEnrollmentRepository enrollments, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationMemberRepository memberRoles, IOrganizationRepository organizations, IAttendanceSheetRepository attendance) : IRequestHandler<CancelTrainingSessionCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(CancelTrainingSessionCommand request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
        await SessionExecutionAccess.EnsureCanEndLifecycleAsync(entity, currentUser, memberRoles, organizations, ct);
        await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(currentUser, memberRoles, trainerAssignments, organizations, entity.OrganizationId, entity.CohortId, ct);
        entity.ExpirePerformances(DateTimeOffset.UtcNow);
        var sheet = await attendance.GetBySessionIdAsync(entity.Id, false, ct);
        if (sheet?.Entries.Any(x => x.Status != AttendanceStatus.Pending) == true)
            throw new ConflictApplicationException("SESSION_CANCEL_WITH_HISTORY");
        entity.RecordEnd(true, request.Reason, currentUser.UserId!.Value, currentUser.DisplayName ?? currentUser.Email ?? currentUser.UserId!.Value.ToString("D"), DateTimeOffset.UtcNow);
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(entity.CohortId, ct);
        return TrainingDeliveryMapper.ToDto(entity, expected, 0, mapper);
    }
}

public sealed class StartTrainingSessionCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser currentUser, IObjectMapper mapper, IEnrollmentRepository enrollments, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationMemberRepository memberRoles, IOrganizationRepository organizations) : IRequestHandler<StartTrainingSessionCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(StartTrainingSessionCommand request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
        await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(currentUser, memberRoles, trainerAssignments, organizations, entity.OrganizationId, entity.CohortId, ct);
        // Keep the existing lifecycle authorization; extend it only to an actively assigned trainer.
        try { CreateTrainingSessionCommandHandler.EnsureTrainerCanManage(entity, currentUser); }
        catch (ForbiddenApplicationException)
        {
            await SessionExecutionAccess.EnsureCanExecuteAsync(entity, currentUser, memberRoles, trainerAssignments, ct);
        }
        if (entity.Status == TrainingSessionStatus.Planned)
        {
            TrainingSessionScheduleGuard.EnsureStartWindow(entity, DateTimeOffset.UtcNow);
            await TrainingSessionScheduleGuard.EnsureActiveSessionAvailableAsync(sessions, enrollments, entity, ct, currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Driving.View));
            entity.RecordStart(currentUser.UserId!.Value, currentUser.DisplayName ?? currentUser.Email ?? currentUser.UserId!.Value.ToString("D"), DateTimeOffset.UtcNow);
        }
        else if (entity.Status != TrainingSessionStatus.InProgress) throw new ConflictApplicationException("SESSION_CANNOT_START");
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(entity.CohortId, ct);
        return TrainingDeliveryMapper.ToDto(entity, expected, 0, mapper);
    }
}

public sealed class CompleteTrainingSessionCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser currentUser, IObjectMapper mapper, IEnrollmentRepository enrollments, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationMemberRepository memberRoles, IOrganizationRepository organizations) : IRequestHandler<CompleteTrainingSessionCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(CompleteTrainingSessionCommand request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
        await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(currentUser, memberRoles, trainerAssignments, organizations, entity.OrganizationId, entity.CohortId, ct);
        await SessionExecutionAccess.EnsureCanEndLifecycleAsync(entity, currentUser, memberRoles, organizations, ct);
        entity.ExpirePerformances(DateTimeOffset.UtcNow);
        if (entity.Status != TrainingSessionStatus.InProgress) throw new ConflictApplicationException("SESSION_CANNOT_COMPLETE");
        entity.RecordEnd(false, request.Reason, currentUser.UserId!.Value, currentUser.DisplayName ?? currentUser.Email ?? currentUser.UserId!.Value.ToString("D"), DateTimeOffset.UtcNow);
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(entity.CohortId, ct);
        return TrainingDeliveryMapper.ToDto(entity, expected, 0, mapper);
    }
}

public sealed class ReleaseSessionParticipantCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser currentUser, IObjectMapper mapper, IEnrollmentRepository enrollments, ICohortTrainerAssignmentRepository trainerAssignments, IOrganizationMemberRepository memberRoles, IOrganizationRepository organizations, IAttendanceSheetRepository attendance) : IRequestHandler<ReleaseSessionParticipantCommand, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(ReleaseSessionParticipantCommand request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, true, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
        await CreateTrainingSessionCommandHandler.EnsureTrainerAssignmentAsync(currentUser, memberRoles, trainerAssignments, organizations, entity.OrganizationId, entity.CohortId, ct);
        await SessionExecutionAccess.EnsureCanEndLifecycleAsync(entity, currentUser, memberRoles, organizations, ct);
        var eligible = await GetAttendanceSheetQueryHandler.ResolveEligibleEnrollmentIdsAsync(entity, enrollments, ct);
        var sheet = await attendance.GetBySessionIdAsync(entity.Id, true, ct);
        sheet?.RemovePendingEnrollment(request.EnrollmentId);
        entity.ReleaseParticipant(request.EnrollmentId, eligible, currentUser.UserId!.Value, currentUser.DisplayName ?? currentUser.Email ?? currentUser.UserId!.Value.ToString("D"), DateTimeOffset.UtcNow);
        return TrainingDeliveryMapper.ToDto(entity, eligible.Length - 1, sheet?.Entries.Count(x => x.Status is AttendanceStatus.Present or AttendanceStatus.Late) ?? 0, mapper);
    }
}

public sealed class GetTrainingSessionsQueryHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, IAttendanceSheetRepository attendance, IEnrollmentRepository enrollments, ILearnerProfileRepository profiles, IPersonRepository people, ICurrentUser currentUser, IObjectMapper mapper) : IRequestHandler<GetTrainingSessionsQuery, IReadOnlyCollection<TrainingSessionDto>>
{
    public async Task<IReadOnlyCollection<TrainingSessionDto>> Handle(GetTrainingSessionsQuery request, CancellationToken ct)
    {
        var query = sessions.Query(false).Include(x => x.Participants).AsQueryable();
        var organizationId = TenantScope.Organization(currentUser);
        if (organizationId.HasValue)
            query = query.Where(x => x.OrganizationId == organizationId.Value);

        if (currentUser.Roles.Contains("PedagoraPilot.Trainer")
            && !currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Sessions.ViewOthers))
        {
            var trainerId = currentUser.UserId?.ToString("D");
            if (string.IsNullOrWhiteSpace(trainerId))
                return Array.Empty<TrainingSessionDto>();
            query = query.Where(x => x.TrainerAuthGateUserId == trainerId);
        }

        Enrollment[] own = Array.Empty<Enrollment>();
        if (LearnerSelfAccess.Applies(currentUser))
        {
            own = await StudentSessionAccess.EnrollmentsAsync(currentUser, profiles, people, enrollments, ct);
            if (own.Length == 0) return Array.Empty<TrainingSessionDto>();
            var ownCohortIds = own.Select(x => x.CohortId).Distinct().ToArray();
            query = query.Where(x => ownCohortIds.Contains(x.CohortId));
        }
        if (request.SiteId.HasValue || request.ProgramId.HasValue)
        {
            var scopedCohorts = cohorts.Query(false);
            if (request.SiteId.HasValue)
                scopedCohorts = scopedCohorts.Where(x => x.SiteId == request.SiteId.Value);
            if (request.ProgramId.HasValue)
            {
                var offeringIds = await offerings.Query(false)
                    .Where(x => x.ProgramId == request.ProgramId.Value)
                    .Select(x => x.Id).ToArrayAsync(ct);
                scopedCohorts = scopedCohorts.Where(x => offeringIds.Contains(x.ProgramOfferingId));
            }
            var allowedCohortIds = await scopedCohorts.Select(x => x.Id).ToArrayAsync(ct);
            query = query.Where(x => allowedCohortIds.Contains(x.CohortId));
        }
        if (request.CohortId.HasValue)
            query = query.Where(x => x.CohortId == request.CohortId.Value);
        if (request.FromUtc.HasValue)
            query = query.Where(x => x.EndsAtUtc >= request.FromUtc.Value.ToUniversalTime());
        if (request.ToUtc.HasValue)
            query = query.Where(x => x.StartsAtUtc <= request.ToUtc.Value.ToUniversalTime());
        if (!string.IsNullOrWhiteSpace(request.Type))
        {
            var type = TrainingDeliveryMapper.ParseType(request.Type);
            query = query.Where(x => x.Type == type);
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<TrainingSessionStatus>(request.Status, true, out var status))
                throw new ValidationApplicationException(ErrorKeys.SessionStatusInvalid);
            query = query.Where(x => x.Status == status);
        }

        var entities = await query.OrderBy(x => x.StartsAtUtc).ToListAsync(ct);
        entities = await TrainingSessionContextualAccess.FilterAsync(entities, cohorts, offerings, currentUser, ct);
        if (LearnerSelfAccess.Applies(currentUser))
            entities = entities.Where(x => own.Any(e => StudentSessionAccess.IsParticipant(x, e))).ToList();
        if (entities.Count == 0)
            return Array.Empty<TrainingSessionDto>();
        var cohortIds = entities.Select(x => x.CohortId).Distinct().ToArray();
        var enrollmentCounts = LearnerSelfAccess.Applies(currentUser)
            ? new Dictionary<CohortId, int>()
            : await enrollments.Query(false).Where(x => cohortIds.Contains(x.CohortId) && x.Status == EnrollmentStatus.Active).GroupBy(x => x.CohortId).Select(x => new { CohortId = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.CohortId, x => x.Count, ct);
        var sessionIds = entities.Select(x => x.Id).ToArray();
        var sheets = await attendance.GetBySessionIdsAsync(sessionIds, false, ct);
        var sheetsBySession = sheets.ToDictionary(x => x.SessionId);
        return entities.Select(entity =>
        {
            if (LearnerSelfAccess.Applies(currentUser))
            {
                var self = StudentSessionAccess.EnsureParticipant(entity, own);
                var ownPresent = sheetsBySession.TryGetValue(entity.Id, out var ownSheet)
                    && ownSheet.Entries.Any(x => x.EnrollmentId == self && x.Status is AttendanceStatus.Present or AttendanceStatus.Late);
                return StudentSessionAccess.Redact(TrainingDeliveryMapper.ToDto(entity, 1, ownPresent ? 1 : 0, mapper), self);
            }
            var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : enrollmentCounts.GetValueOrDefault(entity.CohortId, 0);
            var present = sheetsBySession.TryGetValue(entity.Id, out var sheet) ? sheet.Entries.Count(x => x.Status is AttendanceStatus.Present or AttendanceStatus.Late) : 0;
            return TrainingDeliveryMapper.ToDto(entity, expected, present, mapper);
        }).ToArray();
    }
}

public sealed class GetTrainingSessionQueryHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, IAttendanceSheetRepository attendance, IEnrollmentRepository enrollments, ILearnerProfileRepository profiles, IPersonRepository people, ICurrentUser currentUser, IObjectMapper mapper, IOrganizationMemberRepository? members = null, ICohortTrainerAssignmentRepository? assignments = null) : IRequestHandler<GetTrainingSessionQuery, TrainingSessionDto>
{
    public async Task<TrainingSessionDto> Handle(GetTrainingSessionQuery request, CancellationToken ct)
    {
        var entity = await sessions.GetByIdAsync(request.Id, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(entity.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: false, ct);
        try { CreateTrainingSessionCommandHandler.EnsureTrainerCanView(entity, currentUser); }
        catch (ForbiddenApplicationException)
        {
            if (members is null || assignments is null ||
                !currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Attendance.View))
                throw;
            await TrainingSessionContextualAccess.EnsureAsync(entity, cohorts, offerings, currentUser, manage: true, ct);
            await SessionExecutionAccess.EnsureCanExecuteAsync(entity, currentUser, members, assignments, ct);
        }
        EnrollmentId? self = null;
        if (LearnerSelfAccess.Applies(currentUser))
            self = StudentSessionAccess.EnsureParticipant(entity,
                await StudentSessionAccess.EnrollmentsAsync(currentUser, profiles, people, enrollments, ct));
        var sheet = await attendance.GetBySessionIdAsync(entity.Id, false, ct);
        if (self.HasValue)
        {
            var selfPresent = sheet?.Entries.Any(x => x.EnrollmentId == self.Value && x.Status is AttendanceStatus.Present or AttendanceStatus.Late) == true;
            return StudentSessionAccess.Redact(TrainingDeliveryMapper.ToDto(entity, 1, selfPresent ? 1 : 0, mapper), self.Value);
        }
        var expected = entity.AudienceMode == SessionAudienceMode.SelectedEnrollments ? entity.Participants.Count : await enrollments.CountActiveByCohortAsync(entity.CohortId, ct);
        var present = sheet?.Entries.Count(x => x.Status is AttendanceStatus.Present or AttendanceStatus.Late) ?? 0;
        var dto = TrainingDeliveryMapper.ToDto(entity, expected, present, mapper);
        return dto;
    }
}

public sealed class GetAttendanceSheetQueryHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, IAttendanceSheetRepository sheets, IEnrollmentRepository enrollments, ILearnerProfileRepository learners, IPersonRepository people, ICurrentUser currentUser, IObjectMapper mapper, IOrganizationMemberRepository? members = null, ICohortTrainerAssignmentRepository? assignments = null) : IRequestHandler<GetAttendanceSheetQuery, AttendanceSheetDto>
{
    public async Task<AttendanceSheetDto> Handle(GetAttendanceSheetQuery request, CancellationToken ct)
    {
        var session = await sessions.GetByIdAsync(request.SessionId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(session.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(session, cohorts, offerings, currentUser, manage: false, ct);
        try { CreateTrainingSessionCommandHandler.EnsureTrainerCanView(session, currentUser); }
        catch (ForbiddenApplicationException)
        {
            if (members is null || assignments is null ||
                !currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Attendance.View))
                throw;
            await TrainingSessionContextualAccess.EnsureAsync(session, cohorts, offerings, currentUser, manage: true, ct);
            await SessionExecutionAccess.EnsureCanExecuteAsync(session, currentUser, members, assignments, ct);
        }
        EnrollmentId? self = null;
        if (LearnerSelfAccess.Applies(currentUser))
            self = StudentSessionAccess.EnsureParticipant(session,
                await StudentSessionAccess.EnrollmentsAsync(currentUser, learners, people, enrollments, ct));
        var sheet = await sheets.GetBySessionIdAsync(session.Id, false, ct);
        if (sheet is null)
        {
            // GET remains side-effect free. The sheet is persisted on the first PUT.
            var enrollmentIds = await ResolveEligibleEnrollmentIdsAsync(session, enrollments, ct);
            sheet = AttendanceSheet.Preview(session.OrganizationId, session.Id, session.CohortId, session.PlannedMinutes, enrollmentIds);
        }

        return (await BuildAttendanceDto(sheet, enrollments, learners, people, mapper, ct, self)) with { SessionComment = self.HasValue ? null : session.Comments };
    }

    internal static async Task<EnrollmentId[]> ResolveEligibleEnrollmentIdsAsync(TrainingSession session, IEnrollmentRepository enrollments, CancellationToken ct)
    {
        // Active membership is checked again at the time of marking attendance.
        // Selecting a learner when scheduling a session does not grant permanent eligibility.
        var query = enrollments.Query(false).Where(x =>
            x.OrganizationId == session.OrganizationId &&
            x.CohortId == session.CohortId && x.Status == EnrollmentStatus.Active);
        if (session.AudienceMode == SessionAudienceMode.SelectedEnrollments)
        {
            var selected = session.Participants.Select(x => x.EnrollmentId).Distinct().ToArray();
            query = query.Where(x => selected.Contains(x.Id));
        }
        return await query.Select(x => x.Id).ToArrayAsync(ct);
    }

    internal static async Task<AttendanceSheetDto> BuildAttendanceDto(AttendanceSheet sheet, IEnrollmentRepository enrollments, ILearnerProfileRepository learners, IPersonRepository people, IObjectMapper mapper, CancellationToken ct, EnrollmentId? onlyEnrollmentId = null)
    {
        var selectedEntries = onlyEnrollmentId.HasValue
            ? sheet.Entries.Where(x => x.EnrollmentId == onlyEnrollmentId.Value).ToArray()
            : sheet.Entries.ToArray();
        var entryIds = selectedEntries.Select(x => x.EnrollmentId).Distinct().ToArray();
        var enrollmentRows = await enrollments.Query(false).Where(x => entryIds.Contains(x.Id)).ToListAsync(ct);
        var enrollmentById = enrollmentRows.ToDictionary(x => x.Id);
        var learnerIds = enrollmentRows.Select(x => x.LearnerProfileId).Distinct().ToArray();
        var learnerRows = await learners.Query(false).Where(x => learnerIds.Contains(x.Id)).ToListAsync(ct);
        var learnerById = learnerRows.ToDictionary(x => x.Id);
        var personIds = learnerRows.Select(x => x.PersonId).Distinct().ToArray();
        var personRows = await people.Query(false).Where(x => personIds.Contains(x.Id)).ToListAsync(ct);
        var personById = personRows.ToDictionary(x => x.Id);
        var entries = new List<AttendanceEntryDto>(selectedEntries.Length);
        foreach (var entry in selectedEntries.OrderBy(x => x.EnrollmentId.Value))
        {
            if (!enrollmentById.TryGetValue(entry.EnrollmentId, out var enrollment))
                throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
            if (!learnerById.TryGetValue(enrollment.LearnerProfileId, out var learner))
                throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
            if (!personById.TryGetValue(learner.PersonId, out var person))
                throw new NotFoundApplicationException(ErrorKeys.PersonNotFound);
            var personModel = mapper.Map<Person, PersonReadModel>(person);
            var entryModel = mapper.Map<AttendanceEntry, AttendanceEntryReadModel>(entry);
            entries.Add(new AttendanceEntryDto(entryModel.EnrollmentId.Value, learner.Id.Value, person.Id.Value, personModel.FirstName, personModel.LastName, $"{personModel.FirstName} {personModel.LastName}".Trim(), entryModel.Status.ToString().ToLowerInvariant(), entryModel.ArrivalAtUtc, entryModel.DepartureAtUtc, entryModel.ExpectedMinutes, entryModel.PresentMinutes, entryModel.MissedMinutes, entryModel.CatchupMinutes, entryModel.AddToCatchup, entryModel.Comment));
        }

        return new AttendanceSheetDto(sheet.Id.Value, sheet.SessionId.Value, sheet.CohortId.Value, sheet.ExpectedMinutes, entries.Count(x => x.Status == "present"), entries.Count(x => x.Status == "late"), entries.Count(x => x.Status == "absent"), entries.Count(x => x.Status == "excused"), entries.Sum(x => x.MissedMinutes), entries);
    }
}

public sealed class SaveAttendanceCommandHandler(ITrainingSessionRepository sessions, ICohortRepository cohorts, IProgramOfferingRepository offerings, IAttendanceSheetRepository sheets, IEnrollmentRepository enrollments, ILearnerProfileRepository learners, IPersonRepository people, ICurrentUser currentUser, IObjectMapper mapper, AuditChangeCapture? auditCapture = null, IOrganizationMemberRepository? members = null, ICohortTrainerAssignmentRepository? assignments = null) : IRequestHandler<SaveAttendanceCommand, AttendanceSheetDto>
{
    public async Task<AttendanceSheetDto> Handle(SaveAttendanceCommand request, CancellationToken ct)
    {
        var session = await sessions.GetByIdAsync(request.SessionId, request.UpdateSessionComment, ct) ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        CreateTrainingSessionCommandHandler.EnsureOrganizationScope(session.OrganizationId, currentUser);
        await TrainingSessionContextualAccess.EnsureAsync(session, cohorts, offerings, currentUser, manage: true, ct);
        try { CreateTrainingSessionCommandHandler.EnsureTrainerCanManage(session, currentUser); }
        catch (ForbiddenApplicationException)
        {
            if (members is null || assignments is null ||
                !currentUser.HasPermission(PedagoraPilot.Security.Contracts.PedagoraPilotPermissionCodes.Attendance.Manage))
                throw;
            await TrainingSessionContextualAccess.EnsureAsync(session, cohorts, offerings, currentUser, manage: true, ct);
            await SessionExecutionAccess.EnsureCanExecuteAsync(session, currentUser, members, assignments, ct);
        }
        if (session.Status == TrainingSessionStatus.Cancelled)
            throw new ConflictApplicationException(ErrorKeys.SessionCancelled);
        var active = await GetAttendanceSheetQueryHandler.ResolveEligibleEnrollmentIdsAsync(session, enrollments, ct);
        var allowed = active.ToHashSet();
        var sheet = await sheets.GetBySessionIdAsync(session.Id, true, ct);
        var oldComment = session.Comments;
        var auditBefore = AuditChangeCapture.Attendance(sheet, request.Entries.Select(e => e.EnrollmentId).ToArray());
        if (sheet is null)
        {
            sheet = AttendanceSheet.Create(session.OrganizationId, session.Id, session.CohortId, session.PlannedMinutes, active);
            await sheets.AddAsync(sheet, ct);
        }
        else
        {
            sheet.SynchronizeEnrollments(active);
        }

        foreach (var update in request.Entries)
        {
            var enrollmentId = new EnrollmentId(update.EnrollmentId);
            var enrollment = await enrollments.GetByIdAsync(enrollmentId, false, ct) ?? throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
            if (enrollment.OrganizationId != session.OrganizationId || enrollment.CohortId != session.CohortId)
                throw new ConflictApplicationException(ErrorKeys.AttendanceEnrollmentCohortMismatch);
            // A valid cohort enrollment is not sufficient: the learner must be eligible
            // for this particular session (selected audience or active whole cohort).
            if (!allowed.Contains(enrollmentId))
                throw new ConflictApplicationException(ErrorKeys.AttendanceEnrollmentNotEligible);
            sheet.Record(enrollmentId, TrainingDeliveryMapper.ParseAttendanceStatus(update.Status),
                update.ArrivalAtUtc, update.DepartureAtUtc, update.PresentMinutes, update.AddToCatchup,
                update.Comment, session.StartsAtUtc, session.EndsAtUtc);
        }

        var auditAfter = AuditChangeCapture.Attendance(sheet, request.Entries.Select(e => e.EnrollmentId).ToArray());
        var pendingSubjects = auditBefore.Where(x => x.Field == "attendance.status" && x.Value == "Pending").Select(x => x.SubjectId).ToHashSet();
        var reason = AuditCorrectionReason.Validate(request.AuditReason, auditBefore, auditAfter, "attendance.", x => pendingSubjects.Contains(x.SubjectId));
        if (request.UpdateSessionComment)
        {
            if (request.SessionComment?.Length > 4000)
                throw new ValidationApplicationException("SESSION_COMMENT_TOO_LONG");
            session.SetAttendanceComment(request.SessionComment);
        }
        auditCapture?.Record(request,
            auditBefore.Append(AuditChangeCapture.Field(session.Id.Value,"session.comment",oldComment)),
            auditAfter.Append(AuditChangeCapture.Field(session.Id.Value,"session.comment",session.Comments)),reason);
        sheet.MarkRecorded();
        return (await GetAttendanceSheetQueryHandler.BuildAttendanceDto(sheet, enrollments, learners, people, mapper, ct)) with { SessionComment = session.Comments };
    }
}
