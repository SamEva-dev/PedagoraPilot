using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Access.Invitations;

/// <summary>Explicit, per-address staging-only recovery of an existing pending student invitation.
/// No wildcard allowlists and no grant to an existing AuthGate identity via this path.</summary>
public static class QaInvitationRecoveryPolicy
{
    public static bool IsEnabled(bool isStaging, bool qaEnabled, bool bypassAcceptance,
        bool recoveryEnabled, bool legacyBypass, string? initialPassword) =>
        isStaging && qaEnabled && bypassAcceptance && recoveryEnabled && !legacyBypass &&
        !string.IsNullOrWhiteSpace(initialPassword) && initialPassword.Length >= 8;

    public static bool CanRecover(AccessInvitation invitation, bool enabled,
        IEnumerable<string?> allowedEmails, DateTime utcNow) =>
        enabled && !invitation.ReinvitedAuthGateUserId.HasValue && invitation.IsUsable(utcNow) &&
        string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.Student, StringComparison.OrdinalIgnoreCase) &&
        invitation.CohortId.HasValue && invitation.CohortId.Value != Guid.Empty &&
        allowedEmails.Any(email => !string.IsNullOrWhiteSpace(email) &&
            !email.Contains('*') && !email.Contains('?') &&
            string.Equals(email.Trim(), invitation.Email, StringComparison.OrdinalIgnoreCase));

    // A lost local commit response must never turn an Accepted invitation back into Pending.
    public static bool CanRecordRetryableFailure(AccessInvitation invitation, long reservationVersion) =>
        invitation.Status == AccessInvitationStatus.Processing && invitation.Version == reservationVersion;
}
