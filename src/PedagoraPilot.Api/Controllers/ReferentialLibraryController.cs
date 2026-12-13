using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Security.Contracts;
namespace PedagoraPilot.Api.Controllers;
[ApiController, Authorize]
public sealed class ReferentialLibraryController(IMediator mediator) : ControllerBase
{
    public sealed record SaveRequest(long ExpectedRevision, IReadOnlyCollection<LibraryDocument> Documents);
    [HttpGet("api/v1/referential-versions/{versionId:guid}/library")]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.View)]
    public Task<ReferentialLibraryResult> Get(Guid versionId,CancellationToken ct) => mediator.Send(new GetReferentialLibraryQuery(versionId),ct);
    [HttpPut("api/v1/referential-versions/{versionId:guid}/library/documents")]
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HasPermission(PedagoraPilotPermissionCodes.Referentials.Manage)]
    public Task<ReferentialLibraryResult> Put(Guid versionId,SaveRequest request,CancellationToken ct) => mediator.Send(new SaveLibraryDocumentsCommand(versionId,request.ExpectedRevision,request.Documents),ct);
}
