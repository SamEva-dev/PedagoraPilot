using Microsoft.EntityFrameworkCore;
using System.Text;
using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Security.Contracts;
using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;

namespace PedagoraPilot.Application.Reporting;
internal static class ReportingScope
{
    public static void EnsureOrganization(ICurrentUser current, Guid requested)
    {
        TenantScope.Ensure(current, requested);
    }

    public static Guid? Organization(ICurrentUser current) => TenantScope.Organization(current);

    public static void EnsureOrganizationAggregate(ICurrentUser current)
    {
        if (current.HasContextualScopeRestrictions)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    public static async Task EnsureCohortAsync(Guid cohortId, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current, CancellationToken ct)
    {
        var cohort = await cohorts.GetByIdAsync(new PedagoraPilot.Domain.Identifiers.CohortId(cohortId), false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        TenantScope.Ensure(current, cohort.OrganizationId);
        await ContextualScope.EnsureCanViewCohortAsync(current, cohort, offerings, ct);
    }
}

public sealed class GetOrganizationDashboardHandler(IReportingReadRepository reports, ICurrentUser current) : IRequestHandler<GetOrganizationDashboardQuery, OrganizationDashboardDto>
{
    public async Task<OrganizationDashboardDto> Handle(GetOrganizationDashboardQuery q, CancellationToken ct)
    {
        ReportingScope.EnsureOrganization(current, q.OrganizationId);
        ReportingScope.EnsureOrganizationAggregate(current);
        return await reports.GetOrganizationDashboardAsync(q.OrganizationId, ct) ?? throw new NotFoundApplicationException(ErrorKeys.OrganizationNotFound);
    }
}

public sealed class GetSiteDashboardHandler(IReportingReadRepository reports, ICurrentUser current) : IRequestHandler<GetSiteDashboardQuery, SiteDashboardDto>
{
    public async Task<SiteDashboardDto> Handle(GetSiteDashboardQuery q, CancellationToken ct)
    {
        if (current.HasContextualScopeRestrictions && !current.CanManageSite(q.SiteId))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return await reports.GetSiteDashboardAsync(q.SiteId, ReportingScope.Organization(current), ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.SiteNotFound);
    }
}

public sealed class GetCohortDashboardHandler(IReportingReadRepository reports, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current) : IRequestHandler<GetCohortDashboardQuery, CohortDashboardDto>
{
    public async Task<CohortDashboardDto> Handle(GetCohortDashboardQuery q, CancellationToken ct)
    {
        await ReportingScope.EnsureCohortAsync(q.CohortId, cohorts, offerings, current, ct);
        return await reports.GetCohortDashboardAsync(q.CohortId, ReportingScope.Organization(current), ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
    }
}

public sealed class GetCohortLearnerDashboardsHandler(IReportingReadRepository reports, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current) : IRequestHandler<GetCohortLearnerDashboardsQuery, IReadOnlyCollection<CohortLearnerDashboardDto>>
{
    public async Task<IReadOnlyCollection<CohortLearnerDashboardDto>> Handle(GetCohortLearnerDashboardsQuery q, CancellationToken ct)
    {
        await ReportingScope.EnsureCohortAsync(q.CohortId, cohorts, offerings, current, ct);
        return await reports.GetCohortLearnerDashboardsAsync(q.CohortId, ReportingScope.Organization(current), ct);
    }
}

public sealed class GetCohortDrivingObservationsHandler(IReportingReadRepository reports, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current) : IRequestHandler<GetCohortDrivingObservationsQuery, IReadOnlyCollection<CohortDrivingObservationDto>>
{
    public async Task<IReadOnlyCollection<CohortDrivingObservationDto>> Handle(GetCohortDrivingObservationsQuery q, CancellationToken ct)
    {
        await ReportingScope.EnsureCohortAsync(q.CohortId, cohorts, offerings, current, ct);
        return await reports.GetCohortDrivingObservationsAsync(q.CohortId, ReportingScope.Organization(current), Math.Clamp(q.Take, 1, 100), ct);
    }
}

public sealed class GetMyLearnerDashboardHandler(
    IReportingReadRepository reports,
    IEnrollmentRepository enrollments,
    ILearnerProfileRepository profiles,
    IPersonRepository people,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ICurrentUser current) : IRequestHandler<GetMyLearnerDashboardQuery, CohortLearnerDashboardDto>
{
    public async Task<CohortLearnerDashboardDto> Handle(GetMyLearnerDashboardQuery q, CancellationToken ct)
    {
        var profile = await PedagoraPilot.Application.Training.Learners.LearnerSelfAccess
            .ResolveProfileAsync(profiles, people, current, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);

        var organizationId = ReportingScope.Organization(current);
        var enrollmentQuery = enrollments.Query(false)
            .Where(x => x.LearnerProfileId == profile.Id);

        if (organizationId.HasValue)
            enrollmentQuery = enrollmentQuery.Where(x => x.OrganizationId == organizationId.Value);
        if (q.CohortId.HasValue)
            enrollmentQuery = enrollmentQuery.Where(x => x.CohortId == new PedagoraPilot.Domain.Identifiers.CohortId(q.CohortId.Value));

        var enrollment = await enrollmentQuery
            .OrderByDescending(x => x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Active)
            .ThenByDescending(x => x.EnrolledOn)
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);

        await ReportingScope.EnsureCohortAsync(enrollment.CohortId.Value, cohorts, offerings, current, ct);
        var rows = await reports.GetCohortLearnerDashboardsAsync(enrollment.CohortId.Value, organizationId, ct);
        return rows.SingleOrDefault(x => x.EnrollmentId == enrollment.Id.Value)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
    }
}


internal static class LearnerDetailFallback
{
    public static LearnerDetailReportDto Create(Guid learnerProfileId, string firstName, string lastName, string email)
    {
        var emptySummary = new CohortLearnerDashboardDto(
            Guid.Empty,
            learnerProfileId,
            firstName ?? string.Empty,
            lastName ?? string.Empty,
            "unassigned",
            0, 0, 0, 0, 0, 0, 0, 0,
            0m,
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase),
            0, 0, 0m, 0, 0, 0, 0, 0, 0, 0);

        return new LearnerDetailReportDto(
            Guid.Empty,
            learnerProfileId,
            Guid.Empty,
            Guid.Empty,
            Guid.Empty,
            Guid.Empty,
            string.Empty,
            string.Empty,
            DateOnly.MinValue,
            DateOnly.MinValue,
            firstName ?? string.Empty,
            lastName ?? string.Empty,
            email ?? string.Empty,
            "unassigned",
            emptySummary,
            Array.Empty<LearnerAttendanceDetailDto>(),
            Array.Empty<LearnerSkillDetailDto>(),
            Array.Empty<LearnerTopicDetailDto>(),
            Array.Empty<LearnerDrivingDetailDto>(),
            Array.Empty<LearnerWorkplaceDetailDto>(),
            Array.Empty<LearnerDocumentDetailDto>(),
            null,
            Array.Empty<LearnerHistoryDetailDto>());
    }
}

public sealed class GetLearnerDetailHandler(
    IReportingReadRepository reports,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ILearnerProfileRepository profiles,
    IPersonRepository people,
    IOrganizationMemberRepository members,
    ICurrentUser current) : IRequestHandler<GetLearnerDetailQuery, LearnerDetailReportDto>
{
    public async Task<LearnerDetailReportDto> Handle(GetLearnerDetailQuery q, CancellationToken ct)
    {
        if (PedagoraPilot.Application.Training.Learners.LearnerSelfAccess.Applies(current))
        {
            var self = await PedagoraPilot.Application.Training.Learners.LearnerSelfAccess
                .ResolveProfileAsync(profiles, people, current, ct)
                ?? throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            if (self.Id.Value != q.LearnerProfileId)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        }

        var result = await reports.GetLearnerDetailAsync(q.LearnerProfileId, ReportingScope.Organization(current), q.CohortId, ct);
        if (result is not null)
        {
            await ReportingScope.EnsureCohortAsync(result.CohortId, cohorts, offerings, current, ct);
            // Respect the same trainer visibility rule as /workplace/periods.
            // Learners always retain access to their own stage data.
            if (PedagoraPilot.Application.Workplace.WorkplaceDtoFactory.IsTrainer(current))
                return result with { Workplace = result.Workplace.Where(stage => stage.TrainerVisible).ToArray() };
            return result;
        }

        // A Student created through access management can legitimately have a
        // LearnerProfile before being enrolled in a cohort. Reporting used to
        // start from Enrollment, so such a learner incorrectly became 404.
        var profile = await profiles.GetByIdAsync(new PedagoraPilot.Domain.Identifiers.LearnerProfileId(q.LearnerProfileId), false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
        var person = await people.GetByIdAsync(profile.PersonId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.PersonNotFound);

        if (!PedagoraPilot.Application.Training.Learners.LearnerSelfAccess.Applies(current))
        {
            var organizationId = ReportingScope.Organization(current)
                ?? throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            if (!profile.AuthGateUserId.HasValue)
                throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);

            var studentMembers = await members.GetStudentDirectoryAsync(organizationId, ct);
            if (!studentMembers.Any(x => x.AuthGateUserId == profile.AuthGateUserId.Value))
                throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
        }

        return LearnerDetailFallback.Create(profile.Id.Value, person.FirstName, person.LastName, person.Email);
    }
}

public sealed class GetMyLearnerDetailHandler(
    IReportingReadRepository reports,
    ILearnerProfileRepository profiles,
    IPersonRepository people,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ICurrentUser current) : IRequestHandler<GetMyLearnerDetailQuery, LearnerDetailReportDto>
{
    public async Task<LearnerDetailReportDto> Handle(GetMyLearnerDetailQuery q, CancellationToken ct)
    {
        var profile = await PedagoraPilot.Application.Training.Learners.LearnerSelfAccess
            .ResolveProfileAsync(profiles, people, current, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);

        var result = await reports.GetLearnerDetailAsync(profile.Id.Value, ReportingScope.Organization(current), q.CohortId, ct);
        if (result is not null)
        {
            await ReportingScope.EnsureCohortAsync(result.CohortId, cohorts, offerings, current, ct);
            return result;
        }

        var person = await people.GetByIdAsync(profile.PersonId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.PersonNotFound);
        return LearnerDetailFallback.Create(profile.Id.Value, person.FirstName, person.LastName, person.Email);
    }
}

public sealed class GetCertificationSuccessHandler(IReportingReadRepository reports, ICurrentUser current) : IRequestHandler<GetCertificationSuccessQuery, IReadOnlyCollection<CertificationSuccessRecordDto>>
{
    public async Task<IReadOnlyCollection<CertificationSuccessRecordDto>> Handle(GetCertificationSuccessQuery q, CancellationToken ct)
    {
        ReportingScope.EnsureOrganization(current, q.OrganizationId);
        var rows = await reports.GetCertificationSuccessAsync(q.OrganizationId, ct);
        if (!current.HasContextualScopeRestrictions)
            return rows;
        return rows.Where(x => current.CanViewExam(x.SiteId, x.ProgramId, x.CohortId, x.ExamSessionId)).ToArray();
    }
}

public sealed class GetAttendanceTrendHandler(IReportingReadRepository reports, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current) : IRequestHandler<GetAttendanceTrendQuery, IReadOnlyCollection<ReportingTrendPointDto>>
{
    public async Task<IReadOnlyCollection<ReportingTrendPointDto>> Handle(GetAttendanceTrendQuery q, CancellationToken ct)
    {
        if (q.To < q.From)
            throw new ValidationApplicationException(ErrorKeys.ReportingDateRangeInvalid);
        await ReportingScope.EnsureCohortAsync(q.CohortId, cohorts, offerings, current, ct);
        return await reports.GetAttendanceTrendAsync(q.CohortId, ReportingScope.Organization(current), q.From, q.To, ct);
    }
}

public sealed class GetAuditHandler(IReportingReadRepository reports, ICurrentUser current) : IRequestHandler<GetAuditQuery, PagedAuditDto>
{
    public async Task<PagedAuditDto> Handle(GetAuditQuery q, CancellationToken ct)
    {
        if (!current.IsAuthenticated || !current.HasPermission(PedagoraPilotPermissionCodes.Audit.View))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (q.OrganizationId.HasValue)
            TenantScope.Ensure(current, q.OrganizationId.Value);
        ReportingScope.EnsureOrganizationAggregate(current);
        var organizationId = TenantScope.Organization(current) ?? q.OrganizationId;
        if (q.From.HasValue && q.To.HasValue && q.From.Value > q.To.Value)
            throw new ValidationApplicationException(ErrorKeys.ReportingDateRangeInvalid);
        var filter = AuditQueryPolicy.Normalize(q.Filter);
        if (q.Action?.Length > 160 || q.EntityType?.Length > 160)
            throw new ValidationApplicationException(ErrorKeys.ValidationMaxLength);
        var exporting = q.ExportLimit.HasValue;
        if (exporting && (!q.OrganizationId.HasValue || !current.HasPermission(PedagoraPilotPermissionCodes.Reports.Export)))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var pageSize = exporting ? Math.Clamp(q.ExportLimit!.Value, 1, 10000) : Math.Clamp(q.PageSize, 1, 200);
        var page = exporting ? 1 : Math.Max(1, q.Page);
        if ((long)(page - 1) * pageSize > int.MaxValue)
            throw new ValidationApplicationException(ErrorKeys.ValidationFailed);
        var result = await reports.GetAuditAsync(organizationId, q.Action, q.EntityType, q.UserId,
            q.From?.ToUniversalTime(), q.To?.ToUniversalTime(), page, pageSize, ct, filter with { ExportSnapshot = exporting });
        if (exporting && (result.Total > pageSize || result.Items.Count != result.Total))
            throw new ValidationApplicationException(ErrorKeys.AuditExportLimit);
        return result;
    }
}

public sealed class ExportCohortReportHandler(IReportingReadRepository reports, ICohortRepository cohorts, IProgramOfferingRepository offerings, ICurrentUser current) : IRequestHandler<ExportCohortReportQuery, ReportExportDto>
{
    public async Task<ReportExportDto> Handle(ExportCohortReportQuery q, CancellationToken ct)
    {
        await ReportingScope.EnsureCohortAsync(q.CohortId, cohorts, offerings, current, ct);
        var rows = await reports.GetCohortExportRowsAsync(q.CohortId, ReportingScope.Organization(current), ct);
        if (rows.Count == 0)
            throw new NotFoundApplicationException(ErrorKeys.ReportingNoData);
        static string Csv(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder();
        sb.AppendLine("EnrollmentId;LastName;FirstName;Email;Status;PlannedHours;CompletedHours;CatchupHours;ValidatedTopics;TotalTopics;AverageCompetencyProgress");
        foreach (var row in rows)
            sb.AppendLine($"{row.EnrollmentId};{Csv(row.LastName)};{Csv(row.FirstName)};{Csv(row.Email)};{Csv(row.Status)};{row.PlannedMinutes / 60m:0.##};{row.CompletedMinutes / 60m:0.##};{row.CatchupMinutes / 60m:0.##};{row.ValidatedTopics};{row.TotalTopics};{row.AverageCompetencyProgress:0.##}");
        return new($"cohort-{q.CohortId:N}-{DateTime.UtcNow:yyyyMMddHHmmss}.csv", "text/csv; charset=utf-8", Encoding.UTF8.GetBytes("\uFEFF" + sb.ToString()));
    }
}
