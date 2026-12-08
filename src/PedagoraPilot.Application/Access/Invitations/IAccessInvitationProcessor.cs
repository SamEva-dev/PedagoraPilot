using PedagoraPilot.Domain.Access;

namespace PedagoraPilot.Application.Access.Invitations;

public sealed record AcceptedAccessInvitationResult(Guid UserId, string Email);

public sealed record AccessInvitationPreparation(string Email, bool ExistingActiveIdentity);

public interface IAccessInvitationProcessor
{
    Task ProcessCreatedAsync(Guid invitationId, string token, Guid eventId, CancellationToken ct = default);
    bool CanRecoverQaInvitation(AccessInvitation invitation);
    Task<AcceptedAccessInvitationResult> RecoverQaAsync(Guid organizationId, Guid invitationId, CancellationToken ct = default);
    Task<AccessInvitationPreparation> PrepareAsync(string token, CancellationToken ct = default);
    Task<AcceptedAccessInvitationResult> AcceptAsync(string token, string? password, string? authenticatedEmail, CancellationToken ct = default, Guid? authenticatedSubject = null);
}
