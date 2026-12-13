using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;
[ApiController, Authorize]
public sealed class ReferentialModulesController(IMediator mediator) : ControllerBase
{
    public sealed record SaveRequest(long ExpectedRevision, IReadOnlyCollection<string> EnabledModules);
    [HttpGet("api/v1/referential-versions/{versionId:guid}/modules")]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.View)]
    public Task<ReferentialModulesResult> Get(Guid versionId, CancellationToken ct) => mediator.Send(new GetReferentialModulesQuery(versionId), ct);
    [HttpPut("api/v1/referential-versions/{versionId:guid}/modules")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<ReferentialModulesResult> Put(Guid versionId, SaveRequest request, CancellationToken ct) =>
        mediator.Send(new SaveReferentialModulesCommand(versionId, request.ExpectedRevision, request.EnabledModules), ct);
}
