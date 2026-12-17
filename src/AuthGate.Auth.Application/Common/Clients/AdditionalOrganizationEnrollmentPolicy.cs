using AuthGate.Auth.Application.Common.Clients.Exceptions;

namespace AuthGate.Auth.Application.Common.Clients;

/// <summary>Generic identity/provisioning capability. Application codes and role names are opaque configuration.</summary>
public static class AdditionalOrganizationEnrollmentPolicy
{
    public static bool IsEnabled(ClientApplicationDescriptor application,
        IOrganizationProvisioningProvider provider, ApplicationAccessPolicy accessPolicy) =>
        application.AllowAdditionalOrganizationEnrollment &&
        application.RequiresOrganization && !string.IsNullOrWhiteSpace(application.InitialRole) &&
        provider.SupportsAdditionalOrganizations && accessPolicy.PreserveScopedMemberships;

    public static bool IsEnabled(IApplicationProviderResolver resolver, string clientId,
        string applicationCode, ApplicationAccessPolicy accessPolicy)
    {
        try
        {
            var application = resolver.ResolveApplication(clientId);
            if (!application.AllowAdditionalOrganizationEnrollment ||
                !string.Equals(application.ClientId, clientId, StringComparison.Ordinal) ||
                !string.Equals(application.ApplicationCode, applicationCode, StringComparison.Ordinal))
                return false;
            return IsEnabled(application, resolver.ResolveOrganizationProvider(clientId), accessPolicy);
        }
        catch (ApplicationProviderException) { return false; }
    }
}
