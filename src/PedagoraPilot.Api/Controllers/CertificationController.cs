using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Certification;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;
[ApiController]
[Route("api/v1/certification")]
[Authorize]
public sealed class CertificationController(IMediator mediator) : ControllerBase
{
    [HttpGet("schemes")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.View)]
    public Task<IReadOnlyCollection<CertificationSchemeDto>> Schemes([FromQuery] Guid? referentialVersionId, CancellationToken ct) => mediator.Send(new GetCertificationSchemesQuery(referentialVersionId), ct);
    [HttpPost("schemes")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> CreateScheme(CreateCertificationSchemeRequest r, CancellationToken ct) =>
        mediator.Send(new CreateCertificationSchemeCommand(r.ReferentialVersionId, r.Code, r.Name), ct);

    [HttpPut("schemes/{id:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> UpdateScheme(Guid id, UpdateCertificationSchemeRequest r, CancellationToken ct) =>
        mediator.Send(new UpdateCertificationSchemeCommand(new CertificationSchemeId(id), r), ct);

    [HttpPost("schemes/{id:guid}/duplicate")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> DuplicateScheme(Guid id, DuplicateCertificationSchemeRequest r, CancellationToken ct) =>
        mediator.Send(new DuplicateCertificationSchemeCommand(new CertificationSchemeId(id), r), ct);

    [HttpDelete("schemes/{id:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<bool> DeleteScheme(Guid id, [FromQuery] long expectedVersion, CancellationToken ct) =>
        mediator.Send(new DeleteCertificationSchemeCommand(new CertificationSchemeId(id), expectedVersion), ct);

    [HttpPost("schemes/{id:guid}/archive")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> ArchiveScheme(Guid id, ArchiveCertificationSchemeRequest r, CancellationToken ct) =>
        mediator.Send(new ArchiveCertificationSchemeCommand(new CertificationSchemeId(id), r.ExpectedVersion), ct);

    [HttpPost("schemes/{id:guid}/units")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> AddUnit(Guid id, AddCertificationUnitRequest r, CancellationToken ct) =>
        mediator.Send(new AddCertificationUnitCommand(new CertificationSchemeId(id), r.Code, r.Title, r.SortOrder), ct);

    [HttpPost("schemes/{id:guid}/steps")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> AddStep(Guid id, AddCertificationStepRequest r, CancellationToken ct) =>
        mediator.Send(new AddCertificationStepCommand(new CertificationSchemeId(id), r.UnitId, r.Code, r.Title, r.Kind, r.DurationMinutes, r.SortOrder), ct);

    [HttpPut("schemes/{id:guid}/units/{unitId:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> UpdateUnit(Guid id, Guid unitId, UpdateCertificationUnitRequest r, CancellationToken ct) =>
        mediator.Send(new UpdateCertificationUnitCommand(new CertificationSchemeId(id), unitId, r), ct);

    [HttpDelete("schemes/{id:guid}/units/{unitId:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> RemoveUnit(Guid id, Guid unitId, [FromQuery] long expectedVersion, CancellationToken ct) =>
        mediator.Send(new RemoveCertificationUnitCommand(new CertificationSchemeId(id), unitId, expectedVersion), ct);

    [HttpPut("schemes/{id:guid}/steps/{stepId:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> UpdateStep(Guid id, Guid stepId, UpdateCertificationStepRequest r, CancellationToken ct) =>
        mediator.Send(new UpdateCertificationStepCommand(new CertificationSchemeId(id), stepId, r), ct);

    [HttpDelete("schemes/{id:guid}/steps/{stepId:guid}")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> RemoveStep(Guid id, Guid stepId, [FromQuery] long expectedVersion, CancellationToken ct) =>
        mediator.Send(new RemoveCertificationStepCommand(new CertificationSchemeId(id), stepId, expectedVersion), ct);

    [HttpPost("schemes/{id:guid}/publish")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationSchemeDto> PublishScheme(Guid id, PublishCertificationSchemeRequest r, CancellationToken ct) =>
        mediator.Send(new PublishCertificationSchemeCommand(new CertificationSchemeId(id), r.EffectiveFrom, r.EffectiveTo), ct);

    [HttpGet("sessions")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.View)]
    public Task<IReadOnlyCollection<CertificationExamSessionDto>> Sessions([FromQuery] Guid? cohortId, CancellationToken ct) => mediator.Send(new GetCertificationExamSessionsQuery(cohortId.HasValue ? new CohortId(cohortId.Value) : null), ct);
    // Jury-only read endpoints: handlers enforce active tenant membership and
    // persisted assignment, rather than a browser-selected cohort.
    [HttpGet("jury/sessions")]
    [HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate)]
    public Task<IReadOnlyCollection<CertificationExamSessionDto>> MyJurySessions(CancellationToken ct) =>
        mediator.Send(new GetCertificationExamSessionsQuery(null), ct);

    [HttpGet("jury/schemes")]
    [HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate)]
    public Task<IReadOnlyCollection<CertificationSchemeDto>> MyJurySchemes(CancellationToken ct) =>
        mediator.Send(new GetCertificationSchemesQuery(null), ct);

    [HttpGet("jury/sessions/{id:guid}/candidates")]
    [HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate)]
    public Task<IReadOnlyCollection<CertificationCandidateDto>> MyJuryCandidates(Guid id, CancellationToken ct) =>
        mediator.Send(new GetCertificationCandidatesQuery(new CertificationExamSessionId(id)), ct);

    [HttpPost("sessions")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationExamSessionDto> Create(CreateCertificationExamSessionRequest r, CancellationToken ct) => mediator.Send(new CreateCertificationExamSessionCommand(new CohortId(r.CohortId), new CertificationSchemeId(r.SchemeId), r.Title, r.StartsAtUtc, r.EndsAtUtc, r.Venue), ct);
    [HttpPost("sessions/{id:guid}/plan")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationExamSessionDto> Plan(Guid id, CancellationToken ct) => mediator.Send(new PlanCertificationExamSessionCommand(new CertificationExamSessionId(id)), ct);
    [HttpPost("sessions/{id:guid}/start")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationExamSessionDto> Start(Guid id, CancellationToken ct) => mediator.Send(new StartCertificationExamSessionCommand(new CertificationExamSessionId(id)), ct);
    [HttpPost("sessions/{id:guid}/candidates/from-cohort")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<int> RegisterCandidates(Guid id, CancellationToken ct) => mediator.Send(new RegisterCohortCandidatesCommand(new CertificationExamSessionId(id)), ct);
    [HttpGet("sessions/{id:guid}/candidates")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.CandidateView)]
    public Task<IReadOnlyCollection<CertificationCandidateDto>> Candidates(Guid id, CancellationToken ct) => mediator.Send(new GetCertificationCandidatesQuery(new CertificationExamSessionId(id)), ct);
    [HttpGet("sessions/{id:guid}/jury")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<IReadOnlyCollection<JuryAssignmentDto>> JuryAssignments(Guid id, CancellationToken ct) =>
        mediator.Send(new GetCertificationJuryAssignmentsQuery(new CertificationExamSessionId(id)), ct);
    [HttpPost("sessions/{id:guid}/jury")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<JuryAssignmentDto> AssignJury(Guid id, AssignJuryRequest r, CancellationToken ct) => mediator.Send(new AssignJuryCommand(new CertificationExamSessionId(id), r.AuthGateUserId, r.DisplayName, r.Role), ct);
    [HttpPut("candidates/{id:guid}/eligibility")]
    [HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)]
    public Task<CertificationCandidateDto> Eligibility(Guid id, EvaluateEligibilityRequest r, CancellationToken ct) => mediator.Send(new EvaluateCertificationEligibilityCommand(new CertificationCandidateId(id), r.Eligible, r.Blockers ?? []), ct);
    [HttpPost("candidates/{id:guid}/assessments")]
    [HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate)]
    public Task<CertificationCandidateDto> Assessment(Guid id, RecordCertificationAssessmentRequest r, CancellationToken ct) => mediator.Send(new RecordCertificationAssessmentCommand(new CertificationCandidateId(id), new CertificationStepDefinitionId(r.StepDefinitionId), r.JuryDisplayName, r.Outcome, r.Score, r.Comment, r.AuditReason), ct);
    [HttpPut("candidates/{id:guid}/assessments/batch")]
    [HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate)]
    public Task<CertificationCandidateDto> AssessmentBatch(Guid id, RecordCertificationAssessmentBatchRequest r, CancellationToken ct) =>
        mediator.Send(new RecordCertificationAssessmentBatchCommand(new CertificationCandidateId(id), r.Assessments, r.Finalize, r.AuditReason), ct);
    [HttpPut("candidates/{id:guid}/decision")]
    [HasPermission(PedagoraPilotPermissionCodes.Results.Manage)]
    public Task<CertificationCandidateDto> Decision(Guid id, RecordCertificationDecisionRequest r, CancellationToken ct) => mediator.Send(new RecordCertificationDecisionCommand(new CertificationCandidateId(id), r.Decision, r.Comment), ct);
    [HttpPost("sessions/{id:guid}/publish-results")]
    [HasPermission(PedagoraPilotPermissionCodes.Results.Publish)]
    public Task<CertificationExamSessionDto> Publish(Guid id, CancellationToken ct) => mediator.Send(new PublishCertificationResultsCommand(new CertificationExamSessionId(id)), ct);
}
