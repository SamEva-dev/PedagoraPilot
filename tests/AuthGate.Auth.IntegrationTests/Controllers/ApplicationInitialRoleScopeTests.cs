using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Infrastructure.Persistence;
using AuthGate.Auth.Infrastructure.Persistence.DataSeeding;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using AuthGate.Auth.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AuthGate.Auth.IntegrationTests.Controllers;

public sealed class ApplicationInitialRoleScopeTests
{
    private sealed class Resolver(string app, string role) : IApplicationProviderResolver
    {
        public ClientApplicationDescriptor ResolveApplication(string clientId) => new()
        { ClientId = clientId, ApplicationCode = app, InitialRole = role };
        public IOrganizationProvisioningProvider ResolveOrganizationProvider(string clientId) => throw new NotSupportedException();
    }

    private static AuthDbContext NewDb() => new(new DbContextOptionsBuilder<AuthDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static ApplicationInitialRoleService Service(AuthDbContext db, string app = "locaguest", string role = "TenantOwner") =>
        new(new Resolver(app, role), db, new UpperInvariantLookupNormalizer(),
            NullLogger<ApplicationInitialRoleService>.Instance, new ConfigurationBuilder().Build());

    private static Role MakeRole(string? app, Guid? org = null, string name = "TenantOwner") => new()
    { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), ApplicationCode = app, OrganizationId = org };

    [Fact]
    public async Task Homonyms_SelectOnlyApplicationTemplate_AndRetryDoesNotDuplicate()
    {
        await using var db = NewDb();
        var template = MakeRole("locaguest");
        var custom = MakeRole("locaguest", Guid.NewGuid());
        var foreign = MakeRole("another");
        var platform = MakeRole(null);
        var user = new User { Id = Guid.NewGuid(), UserName = "qa@example.test" };
        db.Roles.AddRange(custom, foreign, platform, template);
        db.Users.Add(user);
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = foreign.Id });
        await db.SaveChangesAsync();
        var service = Service(db);
        await service.ValidateAvailableAsync("locaguest-web");
        Assert.Equal("TenantOwner", await service.EnsureAssignedAsync(user, "locaguest-web"));
        db.ChangeTracker.Clear();
        await service.EnsureAssignedAsync(user, "locaguest-web");
        var ids = await db.UserRoles.Where(x => x.UserId == user.Id).Select(x => x.RoleId).ToListAsync();
        Assert.Equal(2, ids.Count);
        Assert.Contains(template.Id, ids);
        Assert.Contains(foreign.Id, ids);
        Assert.DoesNotContain(custom.Id, ids);
        Assert.DoesNotContain(platform.Id, ids);
    }

    [Fact]
    public async Task MissingTemplate_DoesNotFallbackToForeignOrCustomRole()
    {
        await using var db = NewDb();
        db.Roles.AddRange(MakeRole("locaguest", Guid.NewGuid()), MakeRole("another"), MakeRole(null));
        await db.SaveChangesAsync();
        var service = Service(db);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateAvailableAsync("locaguest-web"));
        Assert.Equal("AUTH_INITIAL_ROLE_NOT_FOUND", error.Message);
        Assert.Empty(await db.UserRoles.ToListAsync());
    }

    [Fact]
    public async Task DuplicateTemplate_FailsClosed()
    {
        await using var db = NewDb();
        db.Roles.AddRange(MakeRole("locaguest"), MakeRole("locaguest"));
        await db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).ValidateAvailableAsync("locaguest-web"));
        Assert.Equal("AUTH_SCOPED_ROLE_AMBIGUOUS", error.Message);
        Assert.Empty(await db.UserRoles.ToListAsync());
    }

    [Fact]
    public async Task OtherApplication_UsesItsOwnConfiguredRole()
    {
        await using var db = NewDb();
        const string name = "PedagoraPilot.OrganizationAdministrator";
        var template = MakeRole("pedagora-pilot", name: name);
        db.Roles.AddRange(template, MakeRole("pedagora-pilot", Guid.NewGuid(), name), MakeRole("another", name: name));
        var user = new User { Id = Guid.NewGuid(), UserName = "qa@example.test" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        Assert.Equal(name, await Service(db, "pedagora-pilot", name).EnsureAssignedAsync(user, "pedagora-pilot-web"));
        Assert.Equal(template.Id, (await db.UserRoles.SingleAsync()).RoleId);
    }
    [Fact]
    public async Task CatalogSeeding_PreservesExistingCustomRole_AndTargetsTemplate()
    {
        await using var db = NewDb();
        var custom = MakeRole("locaguest", Guid.NewGuid());
        custom.Description = "Custom QA role";
        var template = MakeRole("locaguest");
        db.Roles.AddRange(custom, template);
        var catalog = AuthDbSeeder.CreateLegacyAuthorizationManifest();
        var grantCodes = catalog.GetPermissionsForRole("TenantOwner");
        var definition = catalog.Permissions.First(p => p.ApplicationCode == "locaguest"
            && grantCodes.Contains(p.Code));
        var customPermission = new Permission
        {
            Id = Guid.NewGuid(), ApplicationCode = "locaguest", OrganizationId = custom.OrganizationId,
            Code = definition.Code, NormalizedCode = definition.Code.ToUpperInvariant(),
            DisplayName = "Custom QA permission", IsSystemPermission = false
        };
        db.Permissions.Add(customPermission);
        await db.SaveChangesAsync();
        using var roleManager = new RoleManager<Role>(new RoleStore<Role, AuthDbContext, Guid>(db),
            Array.Empty<IRoleValidator<Role>>(), new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), NullLogger<RoleManager<Role>>.Instance);
        var seeder = new AuthDbSeeder(db, null!, roleManager, NullLogger<AuthDbSeeder>.Instance,
            new ConfigurationBuilder().Build());
        await seeder.EnsureRolesAndPermissionsAsync();
        await seeder.EnsureRolesAndPermissionsAsync();
        db.ChangeTracker.Clear();
        var saved = await db.Roles.SingleAsync(r => r.Id == custom.Id);
        Assert.Equal(custom.OrganizationId, saved.OrganizationId);
        Assert.Equal("Custom QA role", saved.Description);
        Assert.Equal(2, await db.Roles.CountAsync(r => r.NormalizedName == "TENANTOWNER"));
        Assert.False(await db.RolePermissions.AnyAsync(p => p.RoleId == custom.Id));
        Assert.True(await db.RolePermissions.AnyAsync(p => p.RoleId == template.Id));
        Assert.False(await db.RolePermissions.AnyAsync(p => p.PermissionId == customPermission.Id));
        foreach (var name in new[] { "DriveOS.WorkforceManager", "DriveOS.ProfessionalMarketplaceManager" })
        {
            var driveRole = await db.Roles.SingleAsync(r => r.Name == name && r.ApplicationCode == "driveos"
                && r.OrganizationId == null);
            var codes = await db.RolePermissions.Where(rp => rp.RoleId == driveRole.Id)
                .Select(rp => rp.Permission.Code).ToListAsync();
            Assert.Equal(catalog.GetPermissionsForRole(name).OrderBy(x => x).ToArray(), codes.OrderBy(x => x).ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialPedagoraScope_RequiresNewUnpersistedAccess(bool accessAlreadyPersisted)
    {
        await using var db = NewDb();
        const string app = "pedagora-pilot", client = "pedagora-pilot-web";
        const string role = "PedagoraPilot.OrganizationAdministrator";
        var user = new User { Id = Guid.NewGuid(), UserName = "owner@example.test" };
        var org = Guid.NewGuid();
        db.Users.Add(user);
        db.Roles.Add(MakeRole(app, name: role));
        await db.SaveChangesAsync();
        var service = Service(db, app, role);
        if (!accessAlreadyPersisted) await service.EnsureAssignedAsync(user, client);
        db.UserAppAccess.Add(new UserAppAccess
        {
            UserId = user.Id, AppId = client, ApplicationCode = app,
            OrganizationId = org, InitialRole = role, Status = "Active"
        });
        if (accessAlreadyPersisted) await service.EnsureAssignedAsync(user, client);
        var policy = ApplicationAccessPolicy.Resolve(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ApplicationAccessPolicies:Applications:{app}:InitialOrganizationScopeGrants:0:ClientId"] = client,
            [$"ApplicationAccessPolicies:Applications:{app}:InitialOrganizationScopeGrants:0:MembershipRole"] = role,
            [$"ApplicationAccessPolicies:Applications:{app}:InitialOrganizationScopeGrants:0:ScopeRole"] = "organization_admin"
        }).Build(), app);
        await ApplicationMembershipWriter.EnsureActiveAsync(db, user.Id, client, app, org, role, default, policy);
        await db.SaveChangesAsync();
        await ApplicationMembershipWriter.EnsureActiveAsync(db, user.Id, client, app, org, role, default, policy);
        await db.SaveChangesAsync();
        var scopes = await db.ProductScopeAssignments.ToListAsync();
        if (accessAlreadyPersisted) Assert.Empty(scopes);
        else
        {
            var scope = Assert.Single(scopes);
            Assert.Equal(org, scope.OrganizationId);
            Assert.Equal(user.Id, scope.UserId);
            Assert.Equal("organization", scope.Scope);
            Assert.True(scope.Active);
        }
    }
    [Theory]
    [InlineData("academy-web", "academy", "Academy.Student", "Academy.Admin")]
    [InlineData("property-web", "property", "Property.Member", "Property.Owner")]
    public async Task AdditionalScopedMembershipPreservesExistingOrganizationsAndRoles(
        string client, string app, string originalRole, string newRole)
    {
        await using var db = NewDb();
        var user = new User { Id = Guid.NewGuid(), UserName = "member@example.test" };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        db.Users.Add(user);
        db.UserAppAccess.Add(new UserAppAccess
        {
            UserId = user.Id, AppId = client, ApplicationCode = app,
            OrganizationId = first, InitialRole = originalRole, Status = "Active", IsDefault = true
        });
        await db.SaveChangesAsync();
        var policy = new ApplicationAccessPolicy(false, true, "missing", "conflict");
        await ApplicationMembershipWriter.EnsureActiveAsync(db, user.Id, client, app, second, newRole, default, policy);
        await db.SaveChangesAsync();
        await ApplicationMembershipWriter.EnsureActiveAsync(db, user.Id, client, app, second, newRole, default, policy);
        await db.SaveChangesAsync();

        var scoped = await db.UserApplicationOrganizationMemberships.Where(m => m.UserId == user.Id).ToListAsync();
        Assert.Equal(2, scoped.Count);
        Assert.Equal(originalRole, Assert.Single(scoped.Where(m => m.OrganizationId == first)).InitialRole);
        Assert.Equal(newRole, Assert.Single(scoped.Where(m => m.OrganizationId == second)).InitialRole);
        var legacy = Assert.Single(await db.UserAppAccess.Where(m => m.UserId == user.Id).ToListAsync());
        Assert.Equal(first, legacy.OrganizationId);
        Assert.Equal(originalRole, legacy.InitialRole);
        Assert.Empty(await db.ProductScopeAssignments.ToListAsync());
        Assert.Empty(await db.UserRoles.ToListAsync());
    }
}
