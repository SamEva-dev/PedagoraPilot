using DomainRelay.Abstractions;
using PedagoraPilot.Infrastructure.Reporting;
using PedagoraPilot.Application.Common.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Reporting;
using PedagoraPilot.Contracts.Reporting;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;
[ApiController]
[Authorize]
[Route("api/v1/reporting")]
public sealed class ReportingController(IMediator mediator) : ControllerBase
{
    [HttpGet("organizations/{organizationId:guid}/dashboard")]
    [StatisticsModuleGuard]
    [HasPermission(PedagoraPilotPermissionCodes.Statistics.View)]
    public async Task<ActionResult<OrganizationDashboardDto>> OrganizationDashboard(Guid organizationId, CancellationToken ct) => Ok(await mediator.Send(new GetOrganizationDashboardQuery(organizationId), ct));
    [HttpGet("organizations/{organizationId:guid}/modules/statistics/status")]
    [HasPermission(PedagoraPilotPermissionCodes.Statistics.View)]
    [StatisticsModuleGuard]
    public IActionResult StatisticsStatus(Guid organizationId) => Ok(new { enabled = true });
    [HttpGet("sites/{siteId:guid}/dashboard")]
    [StatisticsModuleGuard]
    [HasPermission(PedagoraPilotPermissionCodes.Statistics.View)]
    public async Task<ActionResult<SiteDashboardDto>> SiteDashboard(Guid siteId, CancellationToken ct) => Ok(await mediator.Send(new GetSiteDashboardQuery(siteId), ct));
    [HttpGet("cohorts/{cohortId:guid}/dashboard")]
    [StatisticsModuleGuard]
    [HasPermission(PedagoraPilotPermissionCodes.Statistics.View)]
    public async Task<ActionResult<CohortDashboardDto>> CohortDashboard(Guid cohortId, CancellationToken ct) => Ok(await mediator.Send(new GetCohortDashboardQuery(cohortId), ct));
    [HttpGet("cohorts/{cohortId:guid}/learners")]
    [HasPermission(PedagoraPilotPermissionCodes.Learners.View)]
    public async Task<ActionResult<IReadOnlyCollection<CohortLearnerDashboardDto>>> CohortLearners(Guid cohortId, CancellationToken ct) => Ok(await mediator.Send(new GetCohortLearnerDashboardsQuery(cohortId), ct));
    [HttpGet("cohorts/{cohortId:guid}/driving-observations")]
    [HasPermission(PedagoraPilotPermissionCodes.Learners.View)]
    public async Task<ActionResult<IReadOnlyCollection<CohortDrivingObservationDto>>> CohortDrivingObservations(Guid cohortId, [FromQuery] int take = 20, CancellationToken ct = default) => Ok(await mediator.Send(new GetCohortDrivingObservationsQuery(cohortId, take), ct));
    [HttpGet("learners/me/dashboard")]
    public async Task<ActionResult<CohortLearnerDashboardDto>> MyLearnerDashboard([FromQuery] Guid? cohortId, CancellationToken ct) => Ok(await mediator.Send(new GetMyLearnerDashboardQuery(cohortId), ct));
    [HttpGet("learners/{learnerProfileId:guid}/detail")]
    [HasPermission(PedagoraPilotPermissionCodes.Learners.DetailView)]
    public async Task<ActionResult<LearnerDetailReportDto>> LearnerDetail(Guid learnerProfileId, [FromQuery] Guid? cohortId, CancellationToken ct) => Ok(await mediator.Send(new GetLearnerDetailQuery(learnerProfileId, cohortId), ct));
    [HttpGet("learners/me/detail")]
    public async Task<ActionResult<LearnerDetailReportDto>> MyLearnerDetail([FromQuery] Guid? cohortId, CancellationToken ct) => Ok(await mediator.Send(new GetMyLearnerDetailQuery(cohortId), ct));
    [HttpGet("organizations/{organizationId:guid}/certification-success")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.View)]
    public async Task<ActionResult<IReadOnlyCollection<CertificationSuccessRecordDto>>> CertificationSuccess(Guid organizationId, CancellationToken ct) => Ok(await mediator.Send(new GetCertificationSuccessQuery(organizationId), ct));
    [HttpGet("cohorts/{cohortId:guid}/attendance-trend")]
    [StatisticsModuleGuard]
    [HasPermission(PedagoraPilotPermissionCodes.Statistics.View)]
    public async Task<ActionResult<IReadOnlyCollection<ReportingTrendPointDto>>> AttendanceTrend(Guid cohortId, [FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct) => Ok(await mediator.Send(new GetAttendanceTrendQuery(cohortId, from, to), ct));
    [HttpGet("audit")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HasPermission(PedagoraPilotPermissionCodes.Audit.View)]
    public async Task<ActionResult<PagedAuditDto>> Audit([FromQuery] Guid? organizationId, [FromQuery] string? action, [FromQuery] string? entityType, [FromQuery] Guid? userId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] string? search = null,
        [FromQuery] string? category = null, [FromQuery] string? entityId = null,
        [FromQuery] bool changesOnly = false, CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetAuditQuery(organizationId, action, entityType, userId, from, to, page, pageSize,
            new AuditFilterDto(search, category, entityId, changesOnly)), ct));
    [HttpGet("audit/export")]
    [HasPermission(PedagoraPilotPermissionCodes.Audit.View)]
    [HasPermission(PedagoraPilotPermissionCodes.Reports.Export)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ExportAudit([FromQuery] Guid organizationId, [FromQuery] string format,
        [FromQuery] string language, [FromServices] IConfiguration configuration,
        [FromQuery] string? action = null, [FromQuery] string? entityType = null, [FromQuery] Guid? userId = null,
        [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, [FromQuery] string? search = null,
        [FromQuery] string? category = null, [FromQuery] string? entityId = null,
        [FromQuery] bool changesOnly = false, CancellationToken ct = default)
    {
        if (organizationId == Guid.Empty || format is not ("csv" or "pdf") || language is not ("fr" or "en"))
            throw new ValidationApplicationException(ErrorKeys.ValidationFailed);
        var limit = Math.Clamp(configuration.GetValue("Reporting:AuditExportMaxEvents", 1000), 1, 10000);
        var data = await mediator.Send(new GetAuditQuery(organizationId, action, entityType, userId, from, to,
            Filter: new AuditFilterDto(search, category, entityId, changesOnly), ExportLimit: limit), ct);
        ct.ThrowIfCancellationRequested();
        var report = AuditExportRenderer.Render(data, format, language, changesOnly, configuration, ct);
        return File(report.Content, report.ContentType, report.FileName);
    }
    [HttpGet("cohorts/{cohortId:guid}/export")]
    [HasPermission(PedagoraPilotPermissionCodes.Reports.Export)]
    public async Task<IActionResult> ExportCohort(Guid cohortId, CancellationToken ct)
    {
        var report = await mediator.Send(new ExportCohortReportQuery(cohortId), ct);
        return File(report.Content, report.ContentType, report.FileName);
    }
}
