using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Reporting;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;
public sealed class AuditExportAuthorizationTests
{
    [Theory]
    [InlineData(false,true,true,false,false)]
    [InlineData(true,false,true,false,false)]
    [InlineData(true,true,false,false,false)]
    [InlineData(true,true,true,true,false)]
    [InlineData(true,true,true,false,true)]
    public async Task Export_is_denied_before_the_repository_when_unauthorized(bool authenticated,bool audit,bool export,bool restricted,bool foreign)
    {
        var organization=Guid.NewGuid();
        var user=new User(organization,authenticated,audit,export,restricted);
        var handler=new GetAuditHandler(null!,user);
        var query=new GetAuditQuery(foreign?Guid.NewGuid():organization,null,null,null,null,null,ExportLimit:100);
        await Assert.ThrowsAsync<ForbiddenApplicationException>(()=>handler.Handle(query,default));
    }
    [Fact] public async Task Export_requires_an_explicit_organization()
    {
        var handler=new GetAuditHandler(null!,new User(Guid.NewGuid(),true,true,true,false));
        await Assert.ThrowsAsync<ForbiddenApplicationException>(()=>handler.Handle(new(null,null,null,null,null,null,ExportLimit:100),default));
    }
    private sealed class User(Guid organization,bool authenticated,bool audit,bool export,bool restricted) : ICurrentUser
    {
        public bool IsAuthenticated => authenticated;
        public Guid? UserId => Guid.NewGuid();
        public Guid? OrganizationId => organization;
        public string? Application => "pedagora-pilot-web";
        public string? Email => null;
        public string? DisplayName => "QA";
        public IReadOnlySet<string> Roles => new HashSet<string>();
        public IReadOnlySet<string> Permissions => new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => Array.Empty<ContextualScopeAssignment>();
        public bool HasContextualScopeRestrictions => restricted;
        public bool HasPermission(string permission) => permission == PedagoraPilotPermissionCodes.Audit.View ? audit : permission == PedagoraPilotPermissionCodes.Reports.Export && export;
        public bool CanViewSite(Guid siteId) => false;
        public bool CanManageSite(Guid siteId) => false;
        public bool CanViewProgram(Guid siteId, Guid programId) => false;
        public bool CanManageProgram(Guid siteId, Guid programId) => false;
        public bool CanViewCohort(Guid siteId, Guid programId, Guid cohortId) => false;
        public bool CanManageCohort(Guid siteId, Guid programId, Guid cohortId) => false;
        public bool CanViewExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => false;
        public bool CanManageExam(Guid siteId, Guid programId, Guid cohortId, Guid examSessionId) => false;
    }
}
