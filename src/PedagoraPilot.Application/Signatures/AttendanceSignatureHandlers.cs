using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Training.Delivery;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Contracts.Signatures;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Signatures;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Signatures;

internal static class AttendanceSignatureAccess
{
    internal static void RequireAttendance(SignatureEnvelope envelope)
    {
        if (envelope.SourceType != SignatureSourceType.Attendance)
            throw new ValidationApplicationException(ErrorKeys.SignatureSourceInvalid);
    }

    internal static bool IsSigner(SignatureEnvelope envelope, ICurrentUser current) =>
        current.UserId.HasValue && envelope.SignerAuthGateUserId == current.UserId.Value;

    internal static bool IsAuthor(SignatureEnvelope envelope, ICurrentUser current) =>
        current.UserId.HasValue && string.Equals(envelope.RequestedByUserId,
            current.UserId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase);

    internal static Task EnsureStaffAsync(SignatureEnvelope envelope, ICurrentUser current,
        ICohortRepository cohorts, IProgramOfferingRepository offerings,
        ICohortTrainerAssignmentRepository assignments, CancellationToken ct, bool write) =>
        ObservationSignatureAccess.EnsureStaffAccessAsync(envelope, current, cohorts, offerings, assignments, ct, write);

    internal static void EnsureSignable(TrainingSession session, AttendanceSheet sheet, SignatureEnvelope envelope, DateTimeOffset now)
    {
        if (session.OrganizationId != envelope.OrganizationId || session.SiteId != envelope.SiteId ||
            session.CohortId.Value != envelope.CohortId || session.Id.Value != envelope.SourceId ||
            sheet.OrganizationId != envelope.OrganizationId || sheet.CohortId.Value != envelope.CohortId ||
            sheet.SessionId != session.Id)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        if (session.Status == TrainingSessionStatus.Cancelled || session.EndsAtUtc > now ||
            session.Status is not (TrainingSessionStatus.InProgress or TrainingSessionStatus.Completed))
            throw new ConflictApplicationException(ErrorKeys.SignatureAttendanceSessionNotFinished);
        if (sheet.Version != envelope.SourceVersion)
            throw new ConflictApplicationException(ErrorKeys.SignatureAttendanceChanged);
        if (session.AudienceMode == SessionAudienceMode.SelectedEnrollments &&
            !session.Participants.Any(x => x.EnrollmentId == envelope.EnrollmentId))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var entry = sheet.Entries.SingleOrDefault(x => x.EnrollmentId == envelope.EnrollmentId);
        if (entry is null || entry.Status is not (AttendanceStatus.Present or AttendanceStatus.Late) || entry.PresentMinutes <= 0)
            throw new ConflictApplicationException(ErrorKeys.SignatureAttendanceNotSignable);
        // The sheet may not have changed but the session schedule can still be edited.
        // Never request a signature for a stale snapshot with different hours or status.
        try
        {
            using var document = JsonDocument.Parse(envelope.SnapshotJson);
            var data = document.RootElement;
            if (data.GetProperty("SessionId").GetGuid() != session.Id.Value ||
                data.GetProperty("EnrollmentId").GetGuid() != envelope.EnrollmentId.Value ||
                data.GetProperty("StartsAtUtc").GetDateTimeOffset() != session.StartsAtUtc ||
                data.GetProperty("EndsAtUtc").GetDateTimeOffset() != session.EndsAtUtc ||
                data.GetProperty("Status").GetString() != entry.Status.ToString() ||
                data.GetProperty("PresentMinutes").GetInt32() != entry.PresentMinutes ||
                data.GetProperty("MissedMinutes").GetInt32() != entry.MissedMinutes ||
                !SameOptionalInstant(data.GetProperty("ArrivalAtUtc"), entry.ArrivalAtUtc) ||
                !SameOptionalInstant(data.GetProperty("DepartureAtUtc"), entry.DepartureAtUtc))
                throw new ConflictApplicationException(ErrorKeys.SignatureAttendanceChanged);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ConflictApplicationException(ErrorKeys.SignatureAttendanceChanged);
        }
    }

    internal static bool MatchesCurrentAttendance(TrainingSession session, AttendanceSheet sheet,
        SignatureEnvelope envelope, DateTimeOffset now)
    {
        try
        {
            EnsureSignable(session, sheet, envelope, now);
            return true;
        }
        catch (Exception ex) when (ex is ConflictApplicationException or ForbiddenApplicationException)
        {
            return false;
        }
    }

    private static bool SameOptionalInstant(JsonElement item, DateTimeOffset? instant) =>
        item.ValueKind == JsonValueKind.Null ? !instant.HasValue :
        instant.HasValue && item.GetDateTimeOffset() == instant.Value;
}

/// <summary>Requests an individual attendance acknowledgement for a frozen, persisted sheet version.</summary>
public sealed class RequestAttendanceSignatureCommandHandler(
    ISignatureEnvelopeRepository repository, ITrainingSessionRepository sessions,
    IAttendanceSheetRepository sheets, IEnrollmentRepository enrollments,
    ICohortRepository cohorts, IProgramOfferingRepository offerings,
    ICohortTrainerAssignmentRepository assignments, ICurrentUser current, IObjectMapper mapper)
    : IRequestHandler<RequestAttendanceSignatureCommand, SignatureEnvelopeDto>
{
    public async Task<SignatureEnvelopeDto> Handle(RequestAttendanceSignatureCommand request, CancellationToken ct)
    {
        var envelope = await repository.GetByIdAsync(request.Id, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SignatureNotFound);
        AttendanceSignatureAccess.RequireAttendance(envelope);
        await AttendanceSignatureAccess.EnsureStaffAsync(envelope, current, cohorts, offerings, assignments, ct, true);
        if (!AttendanceSignatureAccess.IsAuthor(envelope, current) &&
            !current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Supervise))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        if (envelope.Status == SignatureEnvelopeStatus.Draft)
        {
            var now = DateTimeOffset.UtcNow;
            var session = await sessions.GetByIdAsync(new TrainingSessionId(envelope.SourceId), false, ct)
                ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
            var sheet = await sheets.GetBySessionIdAsync(session.Id, false, ct)
                ?? throw new NotFoundApplicationException(ErrorKeys.AttendanceNotFound);
            AttendanceSignatureAccess.EnsureSignable(session, sheet, envelope, now);
            var enrollment = await enrollments.GetByIdAsync(envelope.EnrollmentId, false, ct)
                ?? throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
            if (enrollment.OrganizationId != envelope.OrganizationId || enrollment.CohortId.Value != envelope.CohortId)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            if (enrollment.Status is EnrollmentStatus.Pending or EnrollmentStatus.Withdrawn or EnrollmentStatus.Cancelled)
                throw new ConflictApplicationException(ErrorKeys.SignatureEnrollmentNotEligible);
            envelope.Request(now, now.AddDays(7)); // DomainEvent -> transaction Outbox -> email
        }
        else if (envelope.Status is not (SignatureEnvelopeStatus.Pending or SignatureEnvelopeStatus.Viewed))
            throw new ConflictApplicationException(ErrorKeys.SignatureTransitionForbidden);
        return SignatureDtoFactory.ToDto(envelope, mapper);
    }
}

/// <summary>Only the exact linked AuthGate account may attest or contest its own attendance.</summary>
public sealed class RespondAttendanceSignatureCommandHandler(
    ISignatureEnvelopeRepository repository, ITrainingSessionRepository sessions,
    IAttendanceSheetRepository sheets, ICurrentUser current, IObjectMapper mapper)
    : IRequestHandler<RespondAttendanceSignatureCommand, SignatureEnvelopeDto>
{
    public async Task<SignatureEnvelopeDto> Handle(RespondAttendanceSignatureCommand request, CancellationToken ct)
    {
        var envelope = await repository.GetByIdAsync(request.Id, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SignatureNotFound);
        AttendanceSignatureAccess.RequireAttendance(envelope);
        TenantScope.Ensure(current, envelope.OrganizationId);
        if (!AttendanceSignatureAccess.IsSigner(envelope, current) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Sign))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var now = DateTimeOffset.UtcNow;
        if (envelope.Status is not (SignatureEnvelopeStatus.Pending or SignatureEnvelopeStatus.Viewed))
            throw new ConflictApplicationException(ErrorKeys.SignatureTransitionForbidden);
        if (envelope.ExpiresAtUtc <= now)
            throw new ConflictApplicationException(ErrorKeys.SignatureExpired);
        // Never allow a learner to confirm an obsolete snapshot after the trainer
        // changed attendance hours, timing, audience or cancelled the session.
        var session = await sessions.GetByIdAsync(new TrainingSessionId(envelope.SourceId), false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        var sheet = await sheets.GetBySessionIdAsync(session.Id, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.AttendanceNotFound);
        AttendanceSignatureAccess.EnsureSignable(session, sheet, envelope, now);
        if (request.Acknowledge)
        {
            var payload = $"attendance|{envelope.Id.Value:N}|{envelope.ContentSha256}|{current.UserId!.Value:N}|{now:O}|{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
            var evidence = "ack-sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
            envelope.Sign(now, evidence);
        }
        else
        {
            // Disagreement is a contestation, NEVER a deletion or mutation of attendance time.
            envelope.Decline(now, request.Comment);
        }
        return SignatureDtoFactory.ToDto(envelope, mapper);
    }
}

public sealed class GetAttendanceSignatureContentQueryHandler(
    ISignatureEnvelopeRepository repository, ICohortRepository cohorts,
    IProgramOfferingRepository offerings, ICohortTrainerAssignmentRepository assignments,
    ICurrentUser current, IObjectMapper mapper, IAttendanceSheetRepository sheets, ITrainingSessionRepository sessions)
    : IRequestHandler<GetAttendanceSignatureContentQuery, SignatureContentDto>
{
    public async Task<SignatureContentDto> Handle(GetAttendanceSignatureContentQuery request, CancellationToken ct)
    {
        var envelope = await repository.GetByIdAsync(request.Id, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SignatureNotFound);
        AttendanceSignatureAccess.RequireAttendance(envelope);
        TenantScope.Ensure(current, envelope.OrganizationId);
        var self = AttendanceSignatureAccess.IsSigner(envelope, current);
        if (!self)
        {
            await AttendanceSignatureAccess.EnsureStaffAsync(envelope, current, cohorts, offerings, assignments, ct, false);
            if (!SignatureVisibilityPolicy.CanReadContent(false,
                    AttendanceSignatureAccess.IsAuthor(envelope, current),
                    current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Supervise), envelope.Status))
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        }
        // Preserve the frozen evidence and its original response. A superseded sheet
        // revision is historical, not a new signable document.
        var sheet = await sheets.GetBySessionIdAsync(new TrainingSessionId(envelope.SourceId), false, ct);
        var isObsolete = sheet is null || sheet.OrganizationId != envelope.OrganizationId
            || sheet.CohortId.Value != envelope.CohortId || sheet.Version != envelope.SourceVersion;
        if (!isObsolete && sheet is not null)
        {
            var session = await sessions.GetByIdAsync(new TrainingSessionId(envelope.SourceId), false, ct);
            isObsolete = session is null || !AttendanceSignatureAccess.MatchesCurrentAttendance(session, sheet, envelope, DateTimeOffset.UtcNow);
        }
        return new SignatureContentDto(SignatureDtoFactory.ToDto(envelope, mapper), envelope.SnapshotJson,
            envelope.ExpiresAtUtc, envelope.ViewedAtUtc, envelope.ResponseComment,
            !isObsolete && self && current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Sign)
                && envelope.Status is (SignatureEnvelopeStatus.Pending or SignatureEnvelopeStatus.Viewed)
                && envelope.ExpiresAtUtc > DateTimeOffset.UtcNow, IsObsolete: isObsolete);
    }
}

public sealed class ListMyAttendanceSignaturesQueryHandler(
    ISignatureEnvelopeRepository repository, ICurrentUser current, IObjectMapper mapper)
    : IRequestHandler<ListMyAttendanceSignaturesQuery, IReadOnlyCollection<SignatureEnvelopeDto>>
{
    public async Task<IReadOnlyCollection<SignatureEnvelopeDto>> Handle(ListMyAttendanceSignaturesQuery request, CancellationToken ct)
    {
        if (!current.UserId.HasValue) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var org = TenantScope.Organization(current);
        if (!org.HasValue) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var rows = await repository.Query(false).Where(x => x.OrganizationId == org.Value
            && x.SignerAuthGateUserId == current.UserId.Value && x.SourceType == SignatureSourceType.Attendance
            && x.Status != SignatureEnvelopeStatus.Draft)
            .OrderByDescending(x => x.RequestedAtUtc).Take(100).ToListAsync(ct);
        return rows.Select(x => SignatureDtoFactory.ToDto(x, mapper)).ToArray();
    }
}

public sealed class ListSessionAttendanceSignaturesQueryHandler(
    ISignatureEnvelopeRepository repository, ITrainingSessionRepository sessions, IAttendanceSheetRepository sheets,
    ICohortRepository cohorts, IProgramOfferingRepository offerings, ICohortTrainerAssignmentRepository assignments,
    ICurrentUser current, IObjectMapper mapper)
    : IRequestHandler<ListSessionAttendanceSignaturesQuery, IReadOnlyCollection<SignatureEnvelopeDto>>
{
    public async Task<IReadOnlyCollection<SignatureEnvelopeDto>> Handle(ListSessionAttendanceSignaturesQuery request, CancellationToken ct)
    {
        if (!current.UserId.HasValue)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (!current.HasPermission(PedagoraPilotPermissionCodes.Signatures.View))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var session = await sessions.GetByIdAsync(request.SessionId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        TenantScope.Ensure(current, session.OrganizationId);
        var cohort = await cohorts.GetByIdAsync(session.CohortId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        if (cohort.OrganizationId != session.OrganizationId || cohort.SiteId != session.SiteId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        await ContextualScope.EnsureCanViewCohortAsync(current, cohort, offerings, ct);
        var isTrainer = string.Equals(session.TrainerAuthGateUserId, current.UserId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase);
        var supervisor = current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Supervise);
        var assignment = await assignments.GetByUserAndCohortAsync(session.OrganizationId, current.UserId.Value, cohort.Id, false, ct);
        if (!isTrainer && !supervisor && assignment?.IsActive != true)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        // The active signing queue is tied to the current saved sheet revision.
        // Historic signed documents remain accessible by their immutable identifiers.
        var sheet = await sheets.GetBySessionIdAsync(session.Id, false, ct);
        if (sheet is null) return Array.Empty<SignatureEnvelopeDto>();
        var rows = await repository.Query(false).Where(x => x.OrganizationId == session.OrganizationId
            && x.SourceType == SignatureSourceType.Attendance && x.SourceId == session.Id.Value
            && x.SourceVersion == sheet.Version)
            .OrderByDescending(x => x.CreatedAtUtc).Take(500).ToListAsync(ct);
        return rows.Where(x => isTrainer && AttendanceSignatureAccess.IsAuthor(x, current) ||
                supervisor || x.Status == SignatureEnvelopeStatus.Signed && assignment?.IsActive == true)
            .Select(x => SignatureDtoFactory.ToDto(x, mapper)).ToArray();
    }
}

/// <summary>Security boundary shared by both personal hour projections.</summary>
internal static class AttendanceHoursAccess
{
    internal static (Guid UserId, Guid OrganizationId) RequireReader(ICurrentUser current, bool ownOnly)
    {
        if (!current.IsAuthenticated || current.UserId is not Guid userId || userId == Guid.Empty ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Signatures.View) ||
            LearnerSelfAccess.Applies(current) != ownOnly)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var organizationId = TenantScope.Organization(current)
            ?? throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (organizationId == Guid.Empty)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return (userId, organizationId);
    }

    internal static async Task<Enrollment[]> OwnEnrollmentsAsync(Guid userId, Guid organizationId,
        ILearnerProfileRepository profiles, IEnrollmentRepository enrollments, CancellationToken ct)
    {
        // Unlike the legacy email fallback, a private hours read requires an explicitly linked identity.
        var profile = await profiles.Query(false).SingleOrDefaultAsync(x => x.AuthGateUserId == userId, ct)
            ?? throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return await enrollments.Query(false)
            .Where(x => x.OrganizationId == organizationId && x.LearnerProfileId == profile.Id)
            .ToArrayAsync(ct);
    }

    internal static async Task<bool> CanViewCohortAsync(ICurrentUser current, Cohort cohort,
        IProgramOfferingRepository offerings, CancellationToken ct)
    {
        var offering = await offerings.GetByIdAsync(cohort.ProgramOfferingId, false, ct);
        return offering is not null && offering.SiteId == cohort.SiteId &&
            current.CanViewCohort(cohort.SiteId, offering.ProgramId, cohort.Id.Value);
    }

    internal static void EnsureSheet(TrainingSession session, AttendanceSheet sheet)
    {
        if (sheet.OrganizationId != session.OrganizationId || sheet.CohortId != session.CohortId ||
            sheet.SessionId != session.Id)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    internal static AttendanceHoursRowDto Row(TrainingSession session, AttendanceSheet sheet,
        AttendanceEntry entry, IEnumerable<SignatureEnvelope> snapshots, DateTimeOffset now)
    {
        var realized = session.Status is (TrainingSessionStatus.InProgress or TrainingSessionStatus.Completed) && session.EndsAtUtc <= now &&
            entry.Status is (AttendanceStatus.Present or AttendanceStatus.Late) ? entry.PresentMinutes : 0;
        var candidates = snapshots.Where(x => x.OrganizationId == session.OrganizationId &&
            x.SiteId == session.SiteId && x.CohortId == session.CohortId.Value &&
            x.SourceType == SignatureSourceType.Attendance && x.SourceId == session.Id.Value &&
            x.SourceVersion == sheet.Version && x.EnrollmentId == entry.EnrollmentId &&
            AttendanceSignatureAccess.MatchesCurrentAttendance(session, sheet, x, now)).ToArray();
        var confirmed = realized > 0 && candidates.Any(x => x.Status == SignatureEnvelopeStatus.Signed)
            ? realized : 0;
        var state = realized == 0 ? "not_applicable" : confirmed > 0 ? "confirmed" :
            candidates.Any(x => x.Status == SignatureEnvelopeStatus.Declined) ? "contested" : "awaiting_confirmation";
        return new AttendanceHoursRowDto(entry.EnrollmentId.Value, realized, confirmed, realized - confirmed, state);
    }
}

/// <summary>Read-side aggregation. No stored counters: confirmed minutes are only counted
/// when the individual signed immutable snapshot matches the current attendance sheet revision.</summary>
public sealed class GetSessionAttendanceHoursQueryHandler(
    ISignatureEnvelopeRepository repository, ITrainingSessionRepository sessions,
    IAttendanceSheetRepository sheets, ICohortRepository cohorts,
    IProgramOfferingRepository offerings, ICohortTrainerAssignmentRepository assignments,
    ICurrentUser current, ILearnerProfileRepository learnerProfiles, IEnrollmentRepository enrollments)
    : IRequestHandler<GetSessionAttendanceHoursQuery, AttendanceHoursSummaryDto>
{
    public async Task<AttendanceHoursSummaryDto> Handle(GetSessionAttendanceHoursQuery request, CancellationToken ct)
    {
        var (userId, organizationId) = AttendanceHoursAccess.RequireReader(current, request.OwnOnly);
        var session = await sessions.GetByIdAsync(request.SessionId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SessionNotFound);
        TenantScope.Ensure(current, session.OrganizationId);
        if (session.OrganizationId != organizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var cohort = await cohorts.GetByIdAsync(session.CohortId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        if (cohort.OrganizationId != organizationId || cohort.SiteId != session.SiteId ||
            !await AttendanceHoursAccess.CanViewCohortAsync(current, cohort, offerings, ct))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        Dictionary<EnrollmentId, Guid?> signerByEnrollment;
        if (request.OwnOnly)
        {
            var own = await AttendanceHoursAccess.OwnEnrollmentsAsync(userId, organizationId, learnerProfiles, enrollments, ct);
            signerByEnrollment = own.Where(x => StudentSessionAccess.IsParticipant(session, x))
                .ToDictionary(x => x.Id, _ => (Guid?)userId);
            if (signerByEnrollment.Count == 0)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        }
        else
        {
            var supervisor = current.HasPermission(PedagoraPilotPermissionCodes.Signatures.Supervise);
            var isTrainer = string.Equals(session.TrainerAuthGateUserId, userId.ToString("D"), StringComparison.OrdinalIgnoreCase);
            var assignment = await assignments.GetByUserAndCohortAsync(organizationId, userId, cohort.Id, false, ct);
            if (!supervisor && !isTrainer && assignment?.IsActive != true)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            // Even staff summaries must not count a signature linked to another identity or
            // include rows from a stale or unrelated enrollment.
            var participants = await (from enrollment in enrollments.Query(false)
                join profile in learnerProfiles.Query(false) on enrollment.LearnerProfileId equals profile.Id
                where enrollment.OrganizationId == organizationId && enrollment.CohortId == cohort.Id
                select new { Enrollment = enrollment, profile.AuthGateUserId }).ToArrayAsync(ct);
            signerByEnrollment = participants.Where(x => StudentSessionAccess.IsParticipant(session, x.Enrollment))
                .ToDictionary(x => x.Enrollment.Id, x => x.AuthGateUserId);
        }
        var sheet = await sheets.GetBySessionIdAsync(session.Id, false, ct);
        if (sheet is null)
            return new AttendanceHoursSummaryDto(session.Id.Value, 0, 0, 0, 0, Array.Empty<AttendanceHoursRowDto>());
        AttendanceHoursAccess.EnsureSheet(session, sheet);
        var envelopes = await repository.Query(false)
            .Where(e => e.OrganizationId == organizationId && e.SourceType == SignatureSourceType.Attendance
                && e.SourceId == session.Id.Value && e.SourceVersion == sheet.Version
                && (!request.OwnOnly || e.SignerAuthGateUserId == userId))
            .ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var rows = sheet.Entries.Where(entry => signerByEnrollment.ContainsKey(entry.EnrollmentId))
            .Select(entry =>
            {
                var signer = signerByEnrollment[entry.EnrollmentId];
                var matching = envelopes.Where(e => signer.HasValue && e.SignerAuthGateUserId == signer.GetValueOrDefault());
                return AttendanceHoursAccess.Row(session, sheet, entry, matching, now);
            }).ToArray();
        return new AttendanceHoursSummaryDto(session.Id.Value, sheet.Version,
            rows.Sum(x => x.RealizedMinutes), rows.Sum(x => x.ConfirmedMinutes), rows.Sum(x => x.AwaitingMinutes), rows);
    }
}

/// <summary>Aggregate only the current learner's attendance across authorized training sessions.</summary>
public sealed class GetMyLearnerAttendanceHoursQueryHandler(
    ICurrentUser current, ILearnerProfileRepository profiles, IEnrollmentRepository enrollments,
    ITrainingSessionRepository sessions, IAttendanceSheetRepository sheets, ISignatureEnvelopeRepository signatures,
    ICohortRepository cohorts, IProgramOfferingRepository offerings)
    : IRequestHandler<GetMyLearnerAttendanceHoursQuery, LearnerAttendanceHoursDto>
{
    public async Task<LearnerAttendanceHoursDto> Handle(GetMyLearnerAttendanceHoursQuery request, CancellationToken ct)
    {
        var (userId, organizationId) = AttendanceHoursAccess.RequireReader(current, ownOnly: true);
        var own = await AttendanceHoursAccess.OwnEnrollmentsAsync(userId, organizationId, profiles, enrollments, ct);
        var realized = 0;
        var confirmed = 0;
        var now = DateTimeOffset.UtcNow;
        var allowedCohortCount = 0;
        foreach (var enrollment in own.Where(x => !request.CohortId.HasValue || x.CohortId.Value == request.CohortId.Value))
        {
            var cohort = await cohorts.GetByIdAsync(enrollment.CohortId, false, ct);
            if (cohort is null || cohort.OrganizationId != organizationId ||
                !await AttendanceHoursAccess.CanViewCohortAsync(current, cohort, offerings, ct)) continue;
            allowedCohortCount++;
            // Query() does not include Participants; load them for selected-enrollment sessions.
            var trainingSessions = await sessions.Query(false).Include(x => x.Participants)
                .Where(x => x.OrganizationId == organizationId && x.CohortId == cohort.Id && x.SiteId == cohort.SiteId &&
                    x.Status != TrainingSessionStatus.Cancelled && x.EndsAtUtc <= now)
                .ToArrayAsync(ct);
            if (trainingSessions.Length == 0) continue;
            var sheetsForSessions = await sheets.GetBySessionIdsAsync(trainingSessions.Select(x => x.Id).ToArray(), false, ct);
            var bySession = trainingSessions.ToDictionary(x => x.Id);
            var snapshots = await signatures.Query(false)
                .Where(x => x.OrganizationId == organizationId && x.SourceType == SignatureSourceType.Attendance
                    && x.EnrollmentId == enrollment.Id && x.SignerAuthGateUserId == userId)
                .ToArrayAsync(ct);
            foreach (var sheet in sheetsForSessions)
            {
                if (!bySession.TryGetValue(sheet.SessionId, out var session) ||
                    !StudentSessionAccess.IsParticipant(session, enrollment)) continue;
                AttendanceHoursAccess.EnsureSheet(session, sheet);
                var entry = sheet.Entries.FirstOrDefault(x => x.EnrollmentId == enrollment.Id);
                if (entry is null) continue;
                var row = AttendanceHoursAccess.Row(session, sheet, entry, snapshots, now);
                realized += row.RealizedMinutes;
                confirmed += row.ConfirmedMinutes;
            }
        }
        if ((request.CohortId.HasValue || own.Length > 0) && allowedCohortCount == 0)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return new LearnerAttendanceHoursDto(realized, confirmed, realized - confirmed);
    }
}
