using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Training.Delivery;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;

[ApiController, Authorize, Route("api/v1/training-sessions/execution")]
[HasPermission(PedagoraPilotPermissionCodes.Sessions.View)]
public sealed class SessionExecutionController(IMediator mediator) : ControllerBase
{
    [HttpGet("cohorts/{cohortId:guid}")]
    public Task<IReadOnlyCollection<ExecutionSessionChoice>> List(Guid cohortId,CancellationToken ct) =>
        mediator.Send(new ListExecutionSessionsQuery(new CohortId(cohortId)),ct);
    [HttpGet("history/{enrollmentId:guid}")]
    public Task<IReadOnlyCollection<LearnerPerformanceHistoryDto>> History(Guid enrollmentId,CancellationToken ct) =>
        mediator.Send(new GetLearnerPerformanceHistoryQuery(new EnrollmentId(enrollmentId)),ct);
    [HttpGet("{sessionId:guid}")]
    public Task<SessionExecutionDto> Get(Guid sessionId,CancellationToken ct) =>
        mediator.Send(new GetSessionExecutionQuery(new TrainingSessionId(sessionId)),ct);
    [HttpPost("{sessionId:guid}/performances"), HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage)]
    public Task<SessionExecutionDto> Begin(Guid sessionId,BeginPerformanceRequest request,CancellationToken ct) =>
        mediator.Send(new BeginSessionPerformanceCommand(new TrainingSessionId(sessionId),request),ct);
    [HttpPost("{sessionId:guid}/performances/{performanceId:guid}/end"), HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage)]
    public Task<SessionExecutionDto> End(Guid sessionId,Guid performanceId,EndPerformanceRequest request,CancellationToken ct) =>
        mediator.Send(new EndSessionPerformanceCommand(new TrainingSessionId(sessionId),performanceId,request),ct);
    [HttpPost("{sessionId:guid}/performances/{performanceId:guid}/assessments"), HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage), HasPermission(PedagoraPilotPermissionCodes.Skills.Evaluate)]
    public Task<SessionExecutionDto> Assess(Guid sessionId,Guid performanceId,AssessPerformanceRequest request,CancellationToken ct) =>
        mediator.Send(new AssessSessionPerformanceCommand(new TrainingSessionId(sessionId),performanceId,request),ct);
}
