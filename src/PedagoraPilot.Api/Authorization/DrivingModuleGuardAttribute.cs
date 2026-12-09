using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Api.Authorization;

/// <summary>Enforces the persisted driving module flag for status and new evaluations.
/// Historical reads remain governed by their existing permissions and scope checks.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DrivingModuleGuardAttribute : TypeFilterAttribute
{
    public DrivingModuleGuardAttribute() : base(typeof(DrivingModuleGuardFilter)) { }
}

public sealed class DrivingModuleGuardFilter(
    IOrganizationRepository organizations,
    IEnrollmentRepository enrollments,
    ICurrentUser current) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!current.IsAuthenticated || current.OrganizationId is not Guid activeOrganizationId || activeOrganizationId == Guid.Empty)
        {
            context.Result = new ForbidResult();
            return;
        }
        var ct = context.HttpContext.RequestAborted;
        if (context.ActionArguments.TryGetValue("organizationId", out var rawOrg) && rawOrg is Guid organizationId)
        {
            if (organizationId != activeOrganizationId) { context.Result = new ForbidResult(); return; }
        }
        else if (context.ActionArguments.TryGetValue("enrollmentId", out var rawEnrollment) && rawEnrollment is Guid enrollmentId && enrollmentId != Guid.Empty)
        {
            var enrollment = await enrollments.GetByIdAsync(new EnrollmentId(enrollmentId), false, ct);
            if (enrollment is null || enrollment.OrganizationId != activeOrganizationId)
            { context.Result = new NotFoundResult(); return; }
        }
        else { context.Result = new BadRequestResult(); return; }

        var organization = await organizations.GetByIdAsync(activeOrganizationId, false, ct);
        if (organization is null) { context.Result = new NotFoundResult(); return; }
        if (!organization.EnabledModules.Contains("driving", StringComparer.OrdinalIgnoreCase))
        {
            context.Result = new ObjectResult(new { code = "ORGANIZATION_MODULE_DISABLED", module = "driving" }) { StatusCode = 403 };
            return;
        }
        await next(); // Existing permission and contextual checks are not replaced.
    }
}
