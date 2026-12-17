using AuthGate.Auth.Application.Common.Clients;
using Moq;
using AuthGate.Auth.Infrastructure.Services;

namespace AuthGate.Auth.Tests.Authorization;

public class AdditionalOrganizationEnrollmentPolicyTests
{
    [Theory]
    [InlineData("academy-web", "academy", "Academy.Admin")]
    [InlineData("property-web", "property", "Property.Landlord")]
    public void SameCapabilitySupportsAnyConfiguredApplication(string client, string app, string role)
    {
        var descriptor = new ClientApplicationDescriptor
        {
            ClientId = client, ApplicationCode = app, InitialRole = role,
            RequiresOrganization = true, AllowSelfRegistration = true, AllowAdditionalOrganizationEnrollment = true
        };
        var provider = new Mock<IOrganizationProvisioningProvider>();
        provider.SetupGet(p => p.SupportsAdditionalOrganizations).Returns(true);
        var access = new ApplicationAccessPolicy(false, true, "missing", "conflict");
        Assert.True(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor, provider.Object, access));
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor with { AllowAdditionalOrganizationEnrollment = false }, provider.Object, access));
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor with { RequiresOrganization = false }, provider.Object, access));
        Assert.True(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor with { AllowSelfRegistration = false }, provider.Object, access)); // independent opt-in, not public signup
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor with { InitialRole = null }, provider.Object, access));
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor, provider.Object, access with { PreserveScopedMemberships = false }));
        provider.SetupGet(p => p.SupportsAdditionalOrganizations).Returns(false);
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(descriptor, provider.Object, access));
    }

    [Fact]
    public void ScopeGrantOnlyAppliesToExactConfiguredClientAndRole()
    {
        var access = new ApplicationAccessPolicy(false, true, "missing", "conflict")
        {
            InitialOrganizationScopeGrants = [new("academy-web", "Academy.Admin", "root")]
        };
        Assert.Equal("root", access.GetInitialOrganizationScopeRole("academy-web", "Academy.Admin"));
        Assert.Null(access.GetInitialOrganizationScopeRole("other-web", "Academy.Admin"));
        Assert.Null(access.GetInitialOrganizationScopeRole("academy-web", "Academy.Student"));
        Assert.Null(new ApplicationAccessPolicy(false, true, "missing", "conflict")
            .GetInitialOrganizationScopeRole("academy-web", "Academy.Admin"));
    }
    [Fact]
    public void ResolvedClientMustMatchTokenBoundClientAndApplication()
    {
        var descriptor = new ClientApplicationDescriptor
        {
            ClientId = "academy-web", ApplicationCode = "academy", InitialRole = "Academy.Admin",
            RequiresOrganization = true, AllowSelfRegistration = true, AllowAdditionalOrganizationEnrollment = true
        };
        var provider = new Mock<IOrganizationProvisioningProvider>();
        provider.SetupGet(p => p.SupportsAdditionalOrganizations).Returns(true);
        var resolver = new Mock<IApplicationProviderResolver>();
        resolver.Setup(r => r.ResolveApplication(It.IsAny<string>())).Returns(descriptor);
        resolver.Setup(r => r.ResolveOrganizationProvider("academy-web")).Returns(provider.Object);
        var access = new ApplicationAccessPolicy(false, true, "missing", "conflict");
        Assert.True(AdditionalOrganizationEnrollmentPolicy.IsEnabled(resolver.Object, "academy-web", "academy", access));
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(resolver.Object, "academy-web", "property", access));
        Assert.False(AdditionalOrganizationEnrollmentPolicy.IsEnabled(resolver.Object, "property-web", "academy", access));
    }
    [Fact]
    public async Task ProvisioningUsesSameOperationKeyAndRejectsUnsupportedProviders()
    {
        var client = new ClientApplicationDescriptor { ClientId = "academy-web", ApplicationCode = "academy",
            RequiresOrganization = true, AllowAdditionalOrganizationEnrollment = true };
        var provider = new Mock<IOrganizationProvisioningProvider>();
        provider.SetupGet(p => p.SupportsAdditionalOrganizations).Returns(true);
        var resolver = new Mock<IApplicationProviderResolver>();
        resolver.Setup(r => r.ResolveApplication(client.ClientId)).Returns(client);
        resolver.Setup(r => r.ResolveOrganizationProvider(client.ClientId)).Returns(provider.Object);
        var id = Guid.NewGuid();
        var request = new ApplicationOrganizationProvisioningRequest { ClientId = client.ClientId, AdditionalProvisioningOperationId = id };
        provider.Setup(p => p.ProvisionAsync(client, request, id.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationOrganizationProvisioningResult { OrganizationId = id });
        var service = new ApplicationOrganizationProvisioningService(resolver.Object);
        Assert.Equal(id, (await service.ProvisionAsync(request))!.OrganizationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProvisionAsync(request, Guid.NewGuid().ToString("D")));
        provider.SetupGet(p => p.SupportsAdditionalOrganizations).Returns(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProvisionAsync(request));
        provider.Verify(p => p.ProvisionAsync(client, request, id.ToString("D"), It.IsAny<CancellationToken>()), Times.Once);
    }
}
