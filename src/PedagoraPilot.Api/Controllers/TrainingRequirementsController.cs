using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Security.Contracts;
namespace PedagoraPilot.Api.Controllers;
[ApiController, Authorize]
public sealed class TrainingRequirementsController(IMediator mediator) : ControllerBase
{
    public sealed record SaveRequest(long ExpectedRevision, ReferentialTrainingRequirements Requirements);
    [HttpGet("api/v1/referential-versions/{versionId:guid}/training-requirements")]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.View)]
    public Task<TrainingRequirementsResult> Get(Guid versionId, CancellationToken ct) => mediator.Send(new GetTrainingRequirementsQuery(versionId), ct);
    [HttpPut("api/v1/referential-versions/{versionId:guid}/training-requirements")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<TrainingRequirementsResult> Put(Guid versionId, SaveRequest request, CancellationToken ct) => mediator.Send(new SaveTrainingRequirementsCommand(versionId, request.ExpectedRevision, request.Requirements), ct);
}
