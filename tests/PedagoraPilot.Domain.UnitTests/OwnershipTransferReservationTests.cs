using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class OwnershipTransferReservationTests
{
    private static OwnershipTransferIntent Intent(Guid? org = null, Guid? actor = null, Guid? target = null) =>
        OwnershipTransferIntent.Reserve(OwnershipTransferId.New(), "pedagora-pilot-web", org ?? Guid.NewGuid(),
            actor ?? Guid.NewGuid(), target ?? Guid.NewGuid(), "Owner", "Trainer", "Direction");
    private static OrganizationMember Member(OwnershipTransferIntent x, bool actor = true) =>
        OrganizationMember.Create(x.OrganizationId, actor ? x.ActorId : x.TargetId, "test@example.invalid", "Test", "Member");
    private static OwnershipTransferReceipt Receipt(OwnershipTransferIntent x) => new(x.Id.Value, x.AppId, x.OrganizationId,
        x.ActorId, x.TargetId, x.PreviousOwnerRole, x.ExpectedOwnerRole, DateTimeOffset.UtcNow, "IamCommitted");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reservation_denies_and_binds_both_members(bool actor)
    {
        var x = Intent(); var m = Member(x, actor);
        m.ReserveOwnershipTransfer(x);
        Assert.False(m.IsActive);
        Assert.True(m.IsReservedForOwnershipTransfer(x));
        Assert.Throws<DomainException>(() => m.SynchronizeIdentity(m.Email, "Test", "Member", true));
        Assert.Throws<DomainException>(() => m.BeginRoleChange("Trainer", "Direction"));
        Assert.Throws<DomainException>(() => m.BeginAccessLifecycle("Active", "Trainer", ["Trainer"]));
        Assert.Throws<DomainException>(() => m.CompleteOwnershipTransferReservation(x));
        x.RecordIamCommit(Receipt(x));
        m.CompleteOwnershipTransferReservation(x);
        Assert.True(m.IsActive);
        Assert.Equal("Active", m.AccessLifecycleState);
        Assert.Null(m.AccessLifecycleFrom);
        Assert.Throws<DomainException>(() => m.CompleteOwnershipTransferReservation(x));
        Assert.Throws<DomainException>(() => m.SynchronizeIdentity(m.Email, "Test", "Member", true));
    }

    [Fact]
    public void Other_operation_cannot_release_member()
    {
        var x = Intent(); var m = Member(x);
        m.ReserveOwnershipTransfer(x);
        var other = Intent(x.OrganizationId, x.ActorId, x.TargetId);
        other.RecordIamCommit(Receipt(other));
        Assert.Throws<DomainException>(() => m.CompleteOwnershipTransferReservation(other));
        Assert.False(m.IsActive);
        Assert.True(m.IsReservedForOwnershipTransfer(x));
    }

    [Fact]
    public void Wrong_tenant_or_nonparticipant_cannot_be_reserved()
    {
        var x = Intent();
        Assert.Throws<DomainException>(() => Member(Intent()).ReserveOwnershipTransfer(x));
        Assert.Throws<DomainException>(() => OrganizationMember.Create(x.OrganizationId, Guid.NewGuid(),
            "test@example.invalid", "Test", "Member").ReserveOwnershipTransfer(x));
    }
}
