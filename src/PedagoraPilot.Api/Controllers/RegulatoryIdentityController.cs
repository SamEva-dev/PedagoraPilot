using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;
[ApiController, Authorize]
public sealed class RegulatoryIdentityController(IMediator mediator) : ControllerBase
{
    public sealed record SaveRequest(long ExpectedRevision, RegulatoryIdentityData Identity);
    public sealed record ApplyTemplateRequest(long ExpectedRevision);
    [HttpPost("api/v1/referential-versions/{versionId:guid}/regulatory-identity/ecsr-template")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<RegulatoryIdentityResult> ApplyTemplate(Guid versionId, ApplyTemplateRequest request, CancellationToken ct) =>
        mediator.Send(new ApplyEcsrTemplateCommand(versionId, request.ExpectedRevision), ct);
    [HttpPost("api/v1/referential-versions/{versionId:guid}/regulatory-identity/motorcycle-template")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<RegulatoryIdentityResult> ApplyMotorcycleTemplate(Guid versionId, ApplyTemplateRequest request, CancellationToken ct) =>
        mediator.Send(new ApplyMotorcycleTemplateCommand(versionId, request.ExpectedRevision), ct);
    [HttpPost("api/v1/referential-versions/{versionId:guid}/regulatory-identity/heavy-vehicle-template")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<RegulatoryIdentityResult> ApplyHeavyVehicleTemplate(Guid versionId, ApplyTemplateRequest request, CancellationToken ct) =>
        mediator.Send(new ApplyHeavyVehicleTemplateCommand(versionId, request.ExpectedRevision), ct);
    [HttpPost("api/v1/referential-versions/{versionId:guid}/regulatory-identity/dea-template")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<RegulatoryIdentityResult> ApplyDeaTemplate(Guid versionId, ApplyTemplateRequest request, CancellationToken ct) =>
        mediator.Send(new ApplyDeaTemplateCommand(versionId, request.ExpectedRevision), ct);
    [HttpGet("api/v1/referential-versions/{versionId:guid}/regulatory-identity")]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.View)]
    public Task<RegulatoryIdentityResult> Get(Guid versionId, CancellationToken ct) => mediator.Send(new GetRegulatoryIdentityQuery(versionId), ct);
    [HttpPut("api/v1/referential-versions/{versionId:guid}/regulatory-identity")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<RegulatoryIdentityResult> Put(Guid versionId, SaveRequest request, CancellationToken ct) =>
        mediator.Send(new SaveRegulatoryIdentityCommand(versionId, request.ExpectedRevision, request.Identity), ct);
}
