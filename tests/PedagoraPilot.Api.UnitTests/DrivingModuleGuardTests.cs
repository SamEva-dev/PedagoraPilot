using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Controllers;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class DrivingModuleGuardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Persisted_flag_controls_module_status_and_recording(bool enabled)
    {
        var org = CreateOrganization(enabled);
        var enrollment = CreateEnrollment(org.Id);
        var repository = new OrgRepository(org);
        foreach (var args in new[]
        {
            new Dictionary<string, object?> { ["organizationId"] = org.Id },
            new Dictionary<string, object?> { ["enrollmentId"] = enrollment.Id.Value }
        })
        {
            var (context, current) = Context(org.Id, args);
            var guard = new DrivingModuleGuardFilter(repository, new EnrollmentRepository(enrollment), current);
            var called = false;
            await guard.OnActionExecutionAsync(context, () => { called = true; return Next(context); });
            Assert.Equal(enabled, called);
            if (enabled) Assert.Null(context.Result);
            else Assert.Equal(403, Assert.IsType<ObjectResult>(context.Result).StatusCode);
        }
        Assert.Equal(2, repository.Reads);
    }

    [Fact]
    public async Task Foreign_organization_status_is_denied_before_repository_access()
    {
        var org = CreateOrganization(true);
        var repository = new OrgRepository(org);
        var (context, current) = Context(Guid.NewGuid(), new() { ["organizationId"] = org.Id });
        var guard = new DrivingModuleGuardFilter(repository, new EnrollmentRepository(null), current);
        await guard.OnActionExecutionAsync(context, () => throw new InvalidOperationException("Foreign request reached action"));
        Assert.IsType<ForbidResult>(context.Result);
        Assert.Equal(0, repository.Reads);
    }

    [Fact]
    public async Task Foreign_enrollment_cannot_use_enabled_flag_of_another_organization()
    {
        var org = CreateOrganization(true);
        var foreign = CreateEnrollment(Guid.NewGuid());
        var repository = new OrgRepository(org);
        var (context, current) = Context(org.Id, new() { ["enrollmentId"] = foreign.Id.Value });
        var guard = new DrivingModuleGuardFilter(repository, new EnrollmentRepository(foreign), current);
        await guard.OnActionExecutionAsync(context, () => throw new InvalidOperationException("Foreign enrollment reached action"));
        Assert.IsType<NotFoundResult>(context.Result);
        Assert.Equal(0, repository.Reads);
    }

    [Fact]
    public void Guard_is_additive_to_existing_permissions_and_does_not_remove_historical_reads()
    {
        var type = typeof(LearningProgressController);
        var status = type.GetMethod(nameof(LearningProgressController.DrivingStatus))!;
        var write = type.GetMethod(nameof(LearningProgressController.RecordDriving))!;
        var history = type.GetMethod(nameof(LearningProgressController.GetDriving))!;
        Assert.NotNull(status.GetCustomAttribute<DrivingModuleGuardAttribute>());
        Assert.Equal("organizations/{organizationId:guid}/modules/driving/status", status.GetCustomAttribute<HttpGetAttribute>()?.Template);
        Assert.True(status.GetCustomAttribute<ResponseCacheAttribute>()?.NoStore == true);
        Assert.Equal(HasPermissionAttribute.PolicyPrefix + PedagoraPilotPermissionCodes.Driving.View, status.GetCustomAttribute<HasPermissionAttribute>()?.Policy);
        Assert.NotNull(write.GetCustomAttribute<DrivingModuleGuardAttribute>());
        Assert.Equal(HasPermissionAttribute.PolicyPrefix + PedagoraPilotPermissionCodes.Driving.Manage, write.GetCustomAttribute<HasPermissionAttribute>()?.Policy);
        Assert.Null(history.GetCustomAttribute<DrivingModuleGuardAttribute>());
        Assert.Equal(HasPermissionAttribute.PolicyPrefix + PedagoraPilotPermissionCodes.Driving.View, history.GetCustomAttribute<HasPermissionAttribute>()?.Policy);
    }

    private static Organization CreateOrganization(bool enabled)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-C034", "Centre C034", "FR", "owner@domain.test", null);
        org.UpdateAdministration("Centre C034", "C034", "", "", "", "", "", "FR", "owner@domain.test", "", "", "",
            "#1456A0", "#F59E0B", "", "Centre", false, true, enabled ? ["planning", "driving"] : ["planning"],
            true, true, true, false, true, "fr", "Europe/Paris", "DD/MM/YYYY", "2026-2027", true, true, 2, true, true);
        return org;
    }

    private static Enrollment CreateEnrollment(Guid organizationId) => Enrollment.Create(organizationId,
        new LearnerProfileId(Guid.NewGuid()), new CohortId(Guid.NewGuid()), new DateOnly(2026, 12, 9));

    private static (ActionExecutingContext Context, HttpCurrentUser Current) Context(Guid organizationId, Dictionary<string, object?> args)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization_id", organizationId.ToString("D"))], "test"))
        };
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return (new ActionExecutingContext(action, [], args, new object()), new HttpCurrentUser(new HttpContextAccessor { HttpContext = http }));
    }

    private static Task<ActionExecutedContext> Next(ActionExecutingContext context) =>
        Task.FromResult(new ActionExecutedContext(context, context.Filters, context.Controller));

    private sealed class OrgRepository(Organization organization) : IOrganizationRepository
    {
        public int Reads { get; private set; }
        public Task<Organization?> GetByIdAsync(Guid id, bool isTracking = false, CancellationToken cancellationToken = default)
        {
            Assert.False(isTracking);
            Reads++;
            return Task.FromResult<Organization?>(id == organization.Id ? organization : null);
        }
        public Task<Organization?> GetByOwnerUserIdAsync(Guid ownerUserId, bool isTracking = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CodeExistsAsync(string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IQueryable<Organization> Query(bool isTracking = false) => throw new NotSupportedException();
        public Task AddAsync(Organization entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Update(Organization entity) => throw new NotSupportedException();
        public void Remove(Organization entity) => throw new NotSupportedException();
    }

    private sealed class EnrollmentRepository(Enrollment? enrollment) : IEnrollmentRepository
    {
        public Task<Enrollment?> GetByIdAsync(EnrollmentId id, bool isTracking = false, CancellationToken cancellationToken = default)
        {
            Assert.False(isTracking);
            return Task.FromResult(enrollment is not null && id == enrollment.Id ? enrollment : null);
        }
        public Task<Enrollment?> GetByLearnerAndCohortAsync(LearnerProfileId learnerProfileId, CohortId cohortId, bool isTracking = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> CountActiveByCohortAsync(CohortId cohortId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> CountSeatOccupyingByCohortAsync(CohortId cohortId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IQueryable<Enrollment> Query(bool isTracking = false) => throw new NotSupportedException();
        public Task AddAsync(Enrollment entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Update(Enrollment entity) => throw new NotSupportedException();
        public void Remove(Enrollment entity) => throw new NotSupportedException();
    }
}
