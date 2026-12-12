using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Contracts.Provisioning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Organizations.Provision;
public sealed class ProvisionOrganizationCommandHandler : IRequestHandler<ProvisionOrganizationCommand, ProvisionOrganizationResponse>
{
    private readonly IOrganizationRepository _organizations;
    private readonly IObjectMapper _mapper;
    private readonly IOrganizationMemberRepository _members;
    public ProvisionOrganizationCommandHandler(IOrganizationRepository organizations, IObjectMapper mapper, IOrganizationMemberRepository members)
    {
        _organizations = organizations;
        _mapper = mapper;
        _members = members;
    }

    public async Task<ProvisionOrganizationResponse> Handle(ProvisionOrganizationCommand request, CancellationToken cancellationToken)
    {
        // Business idempotence in addition to HTTP Idempotency-Key protection.
        var existing = await _organizations.GetByOwnerUserIdAsync(request.ExternalUserId, isTracking: false, cancellationToken);
        if (existing is not null)
        {
            if (request.RequireNew)
                throw new PedagoraPilot.Application.Common.Errors.ConflictApplicationException("REGISTRATION_STATE_CHANGED");
            return _mapper.Map<Organization, ProvisionOrganizationResponse>(existing);
        }
        var code = await GenerateUniqueCodeAsync(cancellationToken);
        // Both entry points provide server-verified owner identity. The direct OIDC
        // flow has a full display name, rather than distinct first and last names.
        var managerName = string.IsNullOrWhiteSpace(request.VerifiedOwnerDisplayName)
            ? string.Join(" ", new[] { request.FirstName, request.LastName }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()))
            : request.VerifiedOwnerDisplayName.Trim();
        var organization = Organization.Provision(request.ExternalUserId, code, request.LegalName,
            request.CountryCode, request.Email, request.Phone, managerName);
        await _organizations.AddAsync(organization, cancellationToken);
        // Only the trusted AuthGate provisioning entry point opts in. The direct
        // OIDC registration flow must still verify remote owner entitlement before
        // creating its projection. Existing organizations are never repaired here.
        if (request.InitializeOwnerProjection)
        {
            var owner = OrganizationMember.Create(organization.Id, request.ExternalUserId,
                request.Email, request.FirstName, request.LastName);
            await _members.AddAsync(owner, cancellationToken);
            await _members.SyncRoleProfilesAsync(owner,
                new[] { PedagoraPilotRoleCodes.OrganizationAdministrator }, true, cancellationToken);
        }
        // The transactional command pipeline commits the organization, member and
        // role profile together. Live AuthGate membership/permissions remain mandatory.
        return _mapper.Map<Organization, ProvisionOrganizationResponse>(organization);
    }

    private async Task<string> GenerateUniqueCodeAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = $"PP-{Guid.NewGuid():N}"[..11].ToUpperInvariant();
            if (!await _organizations.CodeExistsAsync(candidate, cancellationToken))
                return candidate;
        }

        throw new InvalidOperationException("Unable to generate a unique organization code.");
    }
}
