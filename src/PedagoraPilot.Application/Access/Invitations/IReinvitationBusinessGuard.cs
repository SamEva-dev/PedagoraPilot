using PedagoraPilot.Domain.Access;

namespace PedagoraPilot.Application.Access.Invitations;

public interface IReinvitationBusinessGuard
{
    Task ValidateAsync(OrganizationMember member, CancellationToken cancellationToken);
    Task DeactivateOldCohortGrantsAsync(OrganizationMember member, CancellationToken cancellationToken);
}
