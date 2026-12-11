namespace PedagoraPilot.Api.Authorization;

/// <summary>Request-local UI projection from the verified product membership.
/// Never a ClaimsPrincipal role or an authorization decision for a handler.</summary>
public sealed record VerifiedWorkspaceUiRoles(Guid Subject, Guid OrganizationId, string[] Roles);
