using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Controllers;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class AttendanceHoursRouteTests
{
    [Theory]
    [InlineData(nameof(SignaturesController.MyLearnerHours), "attendance/my-hours")]
    [InlineData(nameof(SignaturesController.MySessionAttendanceHours), "attendance/session/{sessionId:guid}/my-hours")]
    [InlineData(nameof(SignaturesController.SessionAttendanceHours), "attendance/session/{sessionId:guid}/hours")]
    public void Hours_routes_are_authenticated_private_reads(string action, string template)
    {
        var controller = typeof(SignaturesController);
        var method = controller.GetMethod(action) ?? throw new InvalidOperationException(action);
        Assert.Equal("api/v1/signatures", controller.GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal(template, method.GetCustomAttribute<HttpGetAttribute>()?.Template);
        Assert.Equal(HasPermissionAttribute.PolicyPrefix + PedagoraPilotPermissionCodes.Signatures.View,
            method.GetCustomAttribute<HasPermissionAttribute>()?.Policy);
        var cache = method.GetCustomAttribute<ResponseCacheAttribute>() ?? throw new InvalidOperationException(action);
        Assert.True(cache.NoStore);
        Assert.Equal(ResponseCacheLocation.None, cache.Location);
        Assert.All(method.GetParameters(), p => Assert.True(p.ParameterType == typeof(CancellationToken) ||
            (p.Name == "sessionId" && p.ParameterType == typeof(Guid)) ||
            (action == nameof(SignaturesController.MyLearnerHours) && p.Name == "cohortId" &&
                p.ParameterType == typeof(Guid?) && p.GetCustomAttribute<FromQueryAttribute>() is not null)));
    }
}
