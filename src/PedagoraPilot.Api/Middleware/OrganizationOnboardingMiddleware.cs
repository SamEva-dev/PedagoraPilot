using Microsoft.AspNetCore.Authorization;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Organizations.Administration;

namespace PedagoraPilot.Api.Middleware;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireOrganizationOnboardingAttribute : Attribute { }

public sealed class OrganizationOnboardingMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ICurrentUser current, IOrganizationRepository organizations,
        OrganizationOnboardingOptions options)
    {
        var endpoint = context.GetEndpoint();
        if ((options.RequireCompleteProfile || options.RequireSiretVerification || options.RequireTrainingDeclarationVerification)
            && endpoint?.Metadata.GetMetadata<RequireOrganizationOnboardingAttribute>() is not null
            && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
            && (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method)))
        {
            if (!current.IsAuthenticated || current.OrganizationId is not Guid organizationId || organizationId == Guid.Empty)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            var organization = await organizations.GetByIdAsync(organizationId, false, context.RequestAborted)
                ?? throw new NotFoundApplicationException(ErrorKeys.OrganizationNotFound);
            if (!OrganizationOnboardingPolicy.Evaluate(organization, options).Ready)
                throw new ValidationApplicationException(OrganizationOnboardingPolicy.ErrorKey);
        }
        await next(context);
    }
}
