using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Common;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class AccessReinvitationTests
{
    private const string Role = "PedagoraPilot.Trainer";
    private static OrganizationMember Create() => OrganizationMember.Create(Guid.NewGuid(), Guid.NewGuid(), "member@example.test", "Member", "Test");
    private static AccessInvitation Invite(OrganizationMember member) => AccessInvitation.Create(member.OrganizationId, member.Email, "Member", "Test", Role, Guid.NewGuid()).Invitation;
    private static void Revoke(OrganizationMember member)
    {
        member.BeginAccessLifecycle("Revoked", Role, new[] { Role });
        member.CompleteAccessLifecycle("Revoked");
    }

    [Fact]
    public void Reinvitation_reuses_guarded_member_and_preserves_lifecycle_authority()
    {
        var member = Create(); var id = member.Id; var user = member.AuthGateUserId;
        Revoke(member);
        var invitation = Invite(member); invitation.BindReinvitation(member); invitation.MarkProcessing();
        member.AcceptReinvitation(invitation, user);
        Assert.True(member.IsActive); Assert.Equal("Active", member.AccessLifecycleState);
        Assert.Equal(id, member.Id); Assert.Equal(user, member.AuthGateUserId);
        Assert.False(invitation.MatchesReinvitation(member));
    }

    [Fact]
    public void Active_and_suspended_members_cannot_be_bound()
    {
        var member = Create();
        Assert.Throws<DomainException>(() => Invite(member).BindReinvitation(member));
        member.BeginAccessLifecycle("Suspended", Role, new[] { Role });
        member.CompleteAccessLifecycle("Suspended");
        Assert.Throws<DomainException>(() => Invite(member).BindReinvitation(member));
    }

    [Fact]
    public void Pending_revocation_cannot_be_bound()
    {
        var member = Create(); member.BeginAccessLifecycle("Revoked", Role, new[] { Role });
        Assert.Throws<DomainException>(() => Invite(member).BindReinvitation(member));
    }

    [Fact]
    public void Other_subject_cannot_accept_even_with_a_valid_invitation()
    {
        var member = Create(); Revoke(member); var invitation = Invite(member);
        invitation.BindReinvitation(member); invitation.MarkProcessing();
        Assert.Throws<DomainException>(() => member.AcceptReinvitation(invitation, Guid.NewGuid()));
        Assert.False(member.IsActive);
    }

    [Fact]
    public void Binding_requires_matching_organization_and_email()
    {
        var member = Create(); Revoke(member);
        var wrongOrganization = AccessInvitation.Create(Guid.NewGuid(), member.Email, "Member", "Test", Role, Guid.NewGuid()).Invitation;
        var wrongEmail = AccessInvitation.Create(member.OrganizationId, "different@example.test", "Member", "Test", Role, Guid.NewGuid()).Invitation;
        Assert.Throws<DomainException>(() => wrongOrganization.BindReinvitation(member));
        Assert.Throws<DomainException>(() => wrongEmail.BindReinvitation(member));
    }

    [Fact]
    public void Legacy_inactive_candidate_retains_legacy_mode_after_confirmed_acceptance()
    {
        var member = Create(); member.SynchronizeIdentity(member.Email, member.FirstName, member.LastName, false);
        var invitation = Invite(member); invitation.BindReinvitation(member); invitation.MarkProcessing();
        member.AcceptReinvitation(invitation, member.AuthGateUserId);
        Assert.True(member.IsActive); Assert.Null(member.AccessLifecycleState);
    }

    [Fact]
    public void Stale_generation_cannot_accept()
    {
        var member = Create(); Revoke(member); var invitation = Invite(member);
        invitation.BindReinvitation(member); invitation.MarkProcessing(); member.RegisterRevoked();
        Assert.Throws<DomainException>(() => member.AcceptReinvitation(invitation, member.AuthGateUserId));
        Assert.False(member.IsActive);
    }

    [Fact]
    public void Reservation_versions_advance_on_retry()
    {
        var member = Create(); Revoke(member); var invitation = Invite(member);
        invitation.BindReinvitation(member); invitation.MarkProcessing(); var firstVersion = invitation.Version;
        invitation.RecordRetryableFailure("ACCESS_REINVITATION_REVIEW"); invitation.MarkProcessing();
        Assert.True(invitation.Version > firstVersion);
    }
}
