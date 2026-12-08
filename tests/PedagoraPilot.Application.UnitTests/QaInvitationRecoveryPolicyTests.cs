using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class QaInvitationRecoveryPolicyTests
{
    private const string Email = "qa-student@example.test";
    private static AccessInvitation Invitation(string? role = null, bool hasCohort = true) =>
        AccessInvitation.Create(Guid.NewGuid(), Email, "QA", "Student",
            role ?? PedagoraPilotRoleCodes.Student, Guid.NewGuid(),
            cohortId: hasCohort ? Guid.NewGuid() : null).Invitation;

    [Theory]
    [InlineData(true, true, true, true, false, "TestOnly!123", true)]
    [InlineData(false, true, true, true, false, "TestOnly!123", false)]
    [InlineData(true, false, true, true, false, "TestOnly!123", false)]
    [InlineData(true, true, false, true, false, "TestOnly!123", false)]
    [InlineData(true, true, true, false, false, "TestOnly!123", false)]
    [InlineData(true, true, true, true, true, "TestOnly!123", false)]
    [InlineData(true, true, true, true, false, null, false)]
    [InlineData(true, true, true, true, false, "short", false)]
    public void Recovery_requires_every_explicit_staging_gate(bool staging, bool qa, bool bypass,
        bool recovery, bool legacyBypass, string? password, bool expected) =>
        Assert.Equal(expected, QaInvitationRecoveryPolicy.IsEnabled(staging, qa, bypass, recovery, legacyBypass, password));

    [Theory]
    [InlineData("qa-student@example.test", true)]
    [InlineData(" QA-STUDENT@EXAMPLE.TEST ", true)]
    [InlineData("other@example.test", false)]
    [InlineData("*@example.test", false)]
    [InlineData("qa-student@*", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_exact_allowlisted_addresses_can_be_recovered(string? allowed, bool expected) =>
        Assert.Equal(expected, QaInvitationRecoveryPolicy.CanRecover(Invitation(), true, new[] { allowed }, DateTime.UtcNow));

    [Fact]
    public void Empty_allowlist_disabled_recovery_wrong_role_or_missing_cohort_are_rejected()
    {
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(Invitation(), true, Array.Empty<string>(), DateTime.UtcNow));
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(Invitation(), false, new[] { Email }, DateTime.UtcNow));
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(Invitation(PedagoraPilotRoleCodes.Trainer), true, new[] { Email }, DateTime.UtcNow));
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(Invitation(hasCohort: false), true, new[] { Email }, DateTime.UtcNow));
    }

    [Fact]
    public void Expired_processing_accepted_and_cancelled_invitations_cannot_be_recovered()
    {
        var expired = Invitation();
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(expired, true, new[] { Email }, expired.ExpiresAtUtc));
        var processing = Invitation(); processing.MarkProcessing();
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(processing, true, new[] { Email }, DateTime.UtcNow));
        var accepted = Invitation(); accepted.MarkProcessing(); accepted.Accept(Guid.NewGuid());
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(accepted, true, new[] { Email }, DateTime.UtcNow));
        var cancelled = Invitation(); cancelled.Cancel();
        Assert.False(QaInvitationRecoveryPolicy.CanRecover(cancelled, true, new[] { Email }, DateTime.UtcNow));
    }

    [Fact]
    public void Only_the_exact_processing_reservation_can_be_restored_to_pending()
    {
        var invitation = Invitation();
        Assert.False(QaInvitationRecoveryPolicy.CanRecordRetryableFailure(invitation, invitation.Version));
        invitation.MarkProcessing();
        Assert.True(QaInvitationRecoveryPolicy.CanRecordRetryableFailure(invitation, invitation.Version));
        Assert.False(QaInvitationRecoveryPolicy.CanRecordRetryableFailure(invitation, invitation.Version + 1));
        invitation.Accept(Guid.NewGuid());
        Assert.False(QaInvitationRecoveryPolicy.CanRecordRetryableFailure(invitation, invitation.Version));
    }

    [Fact]
    public void Cancelled_reservation_cannot_be_reopened_after_a_lost_response()
    {
        var invitation = Invitation(); invitation.MarkProcessing(); invitation.Cancel();
        Assert.False(QaInvitationRecoveryPolicy.CanRecordRetryableFailure(invitation, invitation.Version));
    }
}
