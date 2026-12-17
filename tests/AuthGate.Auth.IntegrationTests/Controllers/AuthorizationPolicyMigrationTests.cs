using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Controllers;
using AuthGate.Auth.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AuthGate.Auth.IntegrationTests.Controllers;

public sealed class AuthorizationPolicyMigrationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

    [Fact]
    public void StrictApplicationCannotUseLegacyVersionedCatalog()
    {
        var c = Config(("LocaGuestAuthorizationV2:Enabled", "true"),
            (AuthorizationPolicyMigration.Section + ":locaguest", "true"));
        Assert.Null(VersionedAuthorizationPolicy.Resolve(c, "locaguest", 2));
        Assert.Throws<InvalidOperationException>(() => InternalMembershipPolicy.Resolve(c, "locaguest"));
    }

    [Fact]
    public void StrictPolicyRequiresAllFlagsAndNoProtectedRoleDelegation()
    {
        var c = Config((AuthorizationPolicyMigration.Section + ":example", "true"));
        const string prefix = "InternalMembershipPolicies:Applications:example:";
        c[prefix + "RequireCanonicalRole"] = "true";
        Assert.Throws<InvalidOperationException>(() => InternalMembershipPolicy.Resolve(c, "example"));
        c[prefix + "AllowVersion2Provisioning"] = "false";
        c[prefix + "SuppressLegacyRows"] = "true";
        c[prefix + "ScopeTokenRevocation"] = "true";
        c[prefix + "CanonicalRoles:0"] = "Owner";
        c[prefix + "CanonicalRoles:1"] = "Member";
        c[prefix + "ProtectedRoles:0"] = "Owner";
        c[prefix + "InvitableRoles:0"] = "Owner";
        Assert.Throws<InvalidOperationException>(() => InternalMembershipPolicy.Resolve(c, "example"));
        c[prefix + "InvitableRoles:0"] = "Member";
        var policy = InternalMembershipPolicy.Resolve(c, "example");
        Assert.True(policy.IsProtectedRole("owner"));
        Assert.Equal(new[] { "Member" }, policy.InvitableRoles);
    }

    [Fact]
    public void StartupRejectsUnknownStrictApplication()
    {
        var c = Config((AuthorizationPolicyMigration.Section + ":example", "true"));
        Assert.Throws<InvalidOperationException>(() => InternalMembershipPolicy.ValidateExplicitPolicies(c));
    }

    [Fact]
    public void StartupRequiresVersionedPolicyAndCatalogWhenV2ProvisioningIsEnabled()
    {
        var c = Config((AuthorizationPolicyMigration.Section + ":example", "true"),
            ("ClientApplications:Clients:example-web:Enabled", "true"),
            ("ClientApplications:Clients:example-web:ApplicationCode", "example"),
            ("InternalMembershipPolicies:Applications:example:RequireCanonicalRole", "true"),
            ("InternalMembershipPolicies:Applications:example:AllowVersion2Provisioning", "true"),
            ("InternalMembershipPolicies:Applications:example:SuppressLegacyRows", "true"),
            ("InternalMembershipPolicies:Applications:example:ScopeTokenRevocation", "true"),
            ("InternalMembershipPolicies:Applications:example:CanonicalRoles:0", "Reader"));
        Assert.Throws<InvalidOperationException>(() => InternalMembershipPolicy.ValidateExplicitPolicies(c));
        c["VersionedAuthorization:Applications:example:Versions:2:Enabled"] = "false";
        c["AuthorizationCatalogs:Applications:example:Versions:2:Enabled"] = "false";
        InternalMembershipPolicy.ValidateExplicitPolicies(c);
    }

    [Fact]
    public void ScopeRenderingRejectsForeignClientAndMissingDimension()
    {
        var c = ScopeConfig();
        var policy = ApplicationScopeClaimPolicy.Resolve(c, "example")!;
        var user = Guid.NewGuid(); var org = Guid.NewGuid(); var site = Guid.NewGuid();
        var a = new ProductScopeAssignment { UserId = user, OrganizationId = org, AppId = "example-web", Scope = "site", SiteId = site };
        Assert.Equal($"example.scope.site:{site:D}", policy.Render(a, user, org));
        Assert.Null(policy.Render(a, Guid.NewGuid(), org));
        Assert.Null(policy.Render(a, user, Guid.NewGuid()));
        a.Active = false;
        Assert.Null(policy.Render(a, user, org));
        a.Active = true; a.AppId = "foreign-web";
        Assert.Null(policy.Render(a, user, org));
        a.AppId = "example-web"; a.SiteId = null;
        Assert.Null(policy.Render(a, user, org));
    }

    [Fact]
    public void ScopeConfigurationCannotBorrowForeignApplicationClient()
    {
        var c = ScopeConfig();
        c["ClientApplications:Clients:example-web:ApplicationCode"] = "other";
        Assert.Null(ApplicationScopeClaimPolicy.Resolve(c, "example"));
    }


    private const string Web = "ClientApplications:Clients:example-web:";
    private const string Mobile = "ClientApplications:Clients:example-mobile:";
    private const string Legacy = "ApplicationAccessPolicies:Applications:example:InitialOrganizationScopeGrants:0:";

    [Fact]
    public void ClientAuthorizationInfersCanonicalClientAndDoesNotDuplicateLegacyGrant()
    {
        var c = ScopeConfig();
        c[Web + "Authorization:ScopeClaims:Enabled"] = "true";
        c[Web + "Authorization:ScopeClaims:Templates:organization"] = "example.scope.organization";
        c[Web + "Authorization:InitialOrganizationScopeGrants:0:MembershipRole"] = "Owner";
        c[Web + "Authorization:InitialOrganizationScopeGrants:0:ScopeRole"] = "admin";
        c[Legacy + "ClientId"] = "example-web";
        c[Legacy + "MembershipRole"] = "Owner";
        c[Legacy + "ScopeRole"] = "old";
        var policy = ApplicationAccessPolicy.Resolve(c, "example");
        Assert.Single(policy.InitialOrganizationScopeGrants);
        Assert.Equal("admin", policy.GetInitialOrganizationScopeRole("example-web", "Owner"));
        Assert.Null(policy.GetInitialOrganizationScopeRole("example-mobile", "Owner"));
        Assert.Equal("example-web", ApplicationScopeClaimPolicy.Resolve(c, "example")!.ClientId);
        Assert.Null(ApplicationScopeClaimPolicy.Resolve(c, "foreign"));
        ClientAuthorizationConfiguration.Validate(c);
    }

    [Fact]
    public void ExplicitDisabledScopesAndGrantsDoNotResurrectLegacyConfiguration()
    {
        var c = ScopeConfig();
        c[Web + "Authorization:ScopeClaims:Enabled"] = "false";
        c[Web + "Authorization:InitialOrganizationScopeGrantsEnabled"] = "false";
        c[Legacy + "ClientId"] = "example-web";
        c[Legacy + "MembershipRole"] = "Owner";
        c[Legacy + "ScopeRole"] = "old";
        Assert.Null(ApplicationScopeClaimPolicy.Resolve(c, "example"));
        Assert.Empty(ApplicationAccessPolicy.Resolve(c, "example").InitialOrganizationScopeGrants);
        ClientAuthorizationConfiguration.Validate(c);
    }

    [Fact]
    public void AmbiguousCanonicalClientAndConflictingSharedPolicyFailClosed()
    {
        var c = ScopeConfig();
        c[Mobile + "Enabled"] = "true";
        c[Mobile + "ApplicationCode"] = "example";
        c[Web + "Authorization:ScopeClaims:Enabled"] = "true";
        c[Mobile + "Authorization:ScopeClaims:Enabled"] = "true";
        Assert.Throws<InvalidOperationException>(() => ClientAuthorizationConfiguration.Validate(c));
        c[Mobile + "Authorization:ScopeClaims:Enabled"] = "false";
        c[Web + "Authorization:PreserveScopedMemberships"] = "true";
        c[Mobile + "Authorization:PreserveScopedMemberships"] = "false";
        Assert.Throws<InvalidOperationException>(() => ClientAuthorizationConfiguration.Validate(c));
    }

    [Fact]
    public void ClientAuthorizationRejectsGrantForNoncanonicalClient()
    {
        var c = ScopeConfig();
        c[Mobile + "Enabled"] = "true";
        c[Mobile + "ApplicationCode"] = "example";
        c[Web + "Authorization:ScopeClaims:Enabled"] = "true";
        c[Mobile + "Authorization:InitialOrganizationScopeGrants:0:MembershipRole"] = "Owner";
        c[Mobile + "Authorization:InitialOrganizationScopeGrants:0:ScopeRole"] = "admin";
        Assert.Throws<InvalidOperationException>(() => ClientAuthorizationConfiguration.Validate(c));
    }

    [Fact]
    public void RequiredRoleIsConfiguredPerApplicationAndValidatedForAdditionalEnrollment()
    {
        var c = ScopeConfig();
        c["ApplicationInitialRoles:RequiredByApplicationCode:example"] = "LegacyOwner";
        Assert.Equal("LegacyOwner", ClientAuthorizationConfiguration.RequiredInitialRole(c, "example"));
        c[Web + "Authorization:RequiredInitialRole"] = "Owner";
        c[Web + "RequiresOrganization"] = "true";
        c[Web + "AllowAdditionalOrganizationEnrollment"] = "true";
        c[Web + "InitialRole"] = "Member";
        Assert.Equal("Owner", ClientAuthorizationConfiguration.RequiredInitialRole(c, "example"));
        Assert.Throws<InvalidOperationException>(() => ClientAuthorizationConfiguration.Validate(c));
        c[Web + "InitialRole"] = "Owner";
        ClientAuthorizationConfiguration.Validate(c);
    }

    private static IConfiguration ScopeConfig() => Config(
        ("ApplicationScopeClaims:Applications:example:Enabled", "true"),
        ("ApplicationScopeClaims:Applications:example:AppId", "example-web"),
        ("ApplicationScopeClaims:Applications:example:Templates:site", "example.scope.site:{siteId}"),
        ("ClientApplications:Clients:example-web:Enabled", "true"),
        ("ClientApplications:Clients:example-web:ApplicationCode", "example"));
}
