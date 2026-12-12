using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Catalog.Programs;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;
[ApiController, Route("api/v1/programs"), Authorize]
public sealed class ProgramsController(IMediator mediator) : ControllerBase
{
    [HttpGet, HasPermission(PedagoraPilotPermissionCodes.Programs.View)]
    public Task<IReadOnlyCollection<TrainingProgramDto>> Get([FromQuery] Guid? organizationId, [FromQuery] Guid? siteId, CancellationToken ct) => mediator.Send(new GetProgramsQuery(organizationId, siteId), ct);
    
    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HttpPost, HasPermission(PedagoraPilotPermissionCodes.Programs.Manage)]
    public async Task<ActionResult<TrainingProgramDto>> Create(CreateProgramRequest r, CancellationToken ct)
    {
        var x = await mediator.Send(new CreateProgramCommand(r.FamilyCode, r.Code, r.Name, r.DescriptionKey, r.EffectiveReferenceVersion, r.Icon, r.DurationHours, r.Status, r.EnabledModules, r.ExternalKey), ct);
        return Created($"/api/v1/programs/{x.Id}", x);
    }

    [HttpDelete("{id:guid}"), HasPermission(PedagoraPilotPermissionCodes.Programs.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteProgramCommand(id), ct);
        return NoContent();
    }

    [HttpPut("{id:guid}"), HasPermission(PedagoraPilotPermissionCodes.Programs.Manage)]
    public Task<TrainingProgramDto> Update(Guid id, UpdateProgramRequest r, CancellationToken ct) => mediator.Send(new UpdateProgramCommand(id, r.FamilyCode, r.Name, r.DescriptionKey, r.EffectiveReferenceVersion, r.Icon, r.DurationHours, r.Status, r.EnabledModules), ct);
    
    [HttpPut("{id:guid}/status"), HasPermission(PedagoraPilotPermissionCodes.Programs.Manage)]
    public Task<TrainingProgramDto> ChangeStatus(Guid id, ChangeProgramStatusRequest r, CancellationToken ct)
        => mediator.Send(new ChangeProgramStatusCommand(id, r.Status), ct);

    [HttpPut("{id:guid}/responsible"), HasPermission(PedagoraPilotPermissionCodes.Programs.Manage)]
    public Task<TrainingProgramDto> AssignResponsible(Guid id, AssignProgramResponsibleRequest r, CancellationToken ct)
        => mediator.Send(new AssignProgramResponsibleCommand(id, r.AuthGateUserId), ct);

    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HttpPut("{id:guid}/sites/{siteId:guid}/offering"), HasPermission(PedagoraPilotPermissionCodes.Programs.Manage)]
    public Task<ProgramOfferingDto> Offering(Guid id, Guid siteId, SetProgramOfferingRequest r, CancellationToken ct) => mediator.Send(new SetProgramOfferingCommand(id, siteId, r.Active), ct);
}
