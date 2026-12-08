using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class OwnershipTransferIntentTests
{
    private const string App = "pedagora-pilot-web";
    private const string Owner = "PedagoraPilot.OrganizationAdministrator";
    private const string Direction = "PedagoraPilot.OrganizationDirection";
    private const string Trainer = "PedagoraPilot.Trainer";
    private static OwnershipTransferIntent New(Guid? org = null, Guid? actor = null, Guid? target = null) =>
        OwnershipTransferIntent.Reserve(OwnershipTransferId.New(), App, org ?? Guid.NewGuid(), actor ?? Guid.NewGuid(),
            target ?? Guid.NewGuid(), Owner, Trainer, Direction);
    private static OwnershipTransferReceipt Receipt(OwnershipTransferIntent x) => new(x.Id.Value, x.AppId, x.OrganizationId,
        x.ActorId, x.TargetId, x.PreviousOwnerRole, x.ExpectedOwnerRole, DateTimeOffset.UtcNow, "IamCommitted");

    [Theory]
    [InlineData("operation")]
    [InlineData("tenant")]
    [InlineData("actor")]
    [InlineData("target")]
    [InlineData("self")]
    [InlineData("client")]
    [InlineData("same-role")]
    [InlineData("wildcard")]
    public void Invalid_intent_cannot_be_reserved(string invalid)
    {
        var actor = Guid.NewGuid();
        Assert.Throws<DomainException>(() => OwnershipTransferIntent.Reserve(
            invalid == "operation" ? OwnershipTransferId.Empty : OwnershipTransferId.New(),
            invalid == "client" ? " " : App, invalid == "tenant" ? Guid.Empty : Guid.NewGuid(),
            invalid == "actor" ? Guid.Empty : actor,
            invalid == "target" ? Guid.Empty : invalid == "self" ? actor : Guid.NewGuid(), Owner,
            invalid == "same-role" ? Owner : Trainer, invalid == "wildcard" ? "*" : Direction));
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("app")]
    [InlineData("tenant")]
    [InlineData("old-user")]
    [InlineData("new-user")]
    [InlineData("old-role")]
    [InlineData("new-role")]
    [InlineData("state")]
    [InlineData("time")]
    [InlineData("offset")]
    public void Wrong_receipt_never_advances_state(string invalid)
    {
        var x = New();
        var r = Receipt(x);
        r = invalid switch
        {
            "operation" => r with { OperationId = Guid.NewGuid() },
            "app" => r with { AppId = "other-app" },
            "tenant" => r with { OrganizationId = Guid.NewGuid() },
            "old-user" => r with { PreviousOwnerUserId = Guid.NewGuid() },
            "new-user" => r with { NewOwnerUserId = Guid.NewGuid() },
            "old-role" => r with { PreviousOwnerRole = Owner },
            "new-role" => r with { NewOwnerRole = Direction },
            "state" => r with { State = "Completed" },
            "time" => r with { CommittedAtUtc = default },
            "offset" => r with { CommittedAtUtc = r.CommittedAtUtc.ToOffset(TimeSpan.FromHours(1)) },
            _ => throw new InvalidOperationException()
        };
        Assert.Throws<DomainException>(() => x.RecordIamCommit(r));
        Assert.Equal(OwnershipTransferState.Reserved, x.State);
        Assert.Null(x.IamCommittedAtUtc);
        Assert.Equal(1L, x.Version);
    }

    [Fact]
    public void Valid_receipt_is_idempotent_and_timestamp_immutable()
    {
        var x = New();
        var r = Receipt(x);
        x.RecordIamCommit(r);
        Assert.Equal(OwnershipTransferState.IamCommitted, x.State);
        Assert.Equal(r.CommittedAtUtc, x.IamCommittedAtUtc);
        Assert.Equal(2L, x.Version);
        x.RecordIamCommit(r);
        Assert.Equal(2L, x.Version);
        Assert.Throws<DomainException>(() => x.RecordIamCommit(r with { CommittedAtUtc = r.CommittedAtUtc.AddSeconds(1) }));
        Assert.Equal(2L, x.Version);
    }

    private static OrganizationMember Member(Guid org, Guid user, string role, bool guarded = true)
    {
        var member = OrganizationMember.Create(org, user, "member@example.invalid", "Test", "Member");
        // Use the existing lifecycle API to produce a managed Active member fixture.
        if (guarded)
        {
            member.BeginAccessLifecycle("Suspended", role, [role]);
            member.CompleteAccessLifecycle("Suspended");
            member.BeginAccessLifecycle("Active", role, [role]);
            member.CompleteAccessLifecycle("Active");
        }
        return member;
    }

    [Theory]
    [InlineData("no-receipt")]
    [InlineData("wrong-tenant")]
    [InlineData("owner-unchanged")]
    [InlineData("old-role")]
    [InlineData("new-role")]
    [InlineData("old-unguarded")]
    [InlineData("new-unguarded")]
    [InlineData("old-inactive")]
    [InlineData("new-inactive")]
    public void Completion_requires_reconciled_guarded_projections(string invalid)
    {
        var org = Organization.Provision(Guid.NewGuid(), "OWN-TEST", "Ownership test", "FR", "contact@example.invalid", null);
        var x = New(org.Id, org.OwnerUserId);
        var old = Member(org.Id, x.ActorId, Direction, invalid != "old-unguarded");
        var next = Member(org.Id, x.TargetId, Owner, invalid != "new-unguarded");
        if (invalid != "no-receipt") x.RecordIamCommit(Receipt(x));
        if (invalid != "owner-unchanged") org.CompleteOwnershipTransfer(x.ActorId, next);
        if (invalid == "old-inactive") old.BeginAccessLifecycle("Suspended", Direction, [Direction]);
        if (invalid == "new-inactive") next.BeginAccessLifecycle("Suspended", Owner, [Owner]);
        if (invalid == "wrong-tenant") old = Member(Guid.NewGuid(), x.ActorId, Direction);
        Assert.Throws<DomainException>(() => x.MarkCompleted(org, old, next,
            invalid == "old-role" ? [Owner] : [Direction], invalid == "new-role" ? [Trainer] : [Owner]));
        Assert.NotEqual(OwnershipTransferState.Completed, x.State);
        Assert.Null(x.CompletedAtUtc);
    }

    [Fact]
    public void Completed_intent_is_historical_even_after_later_transfer()
    {
        var org = Organization.Provision(Guid.NewGuid(), "OWN-TEST", "Ownership test", "FR", "contact@example.invalid", null);
        var x = New(org.Id, org.OwnerUserId);
        var old = Member(org.Id, x.ActorId, Direction);
        var next = Member(org.Id, x.TargetId, Owner);
        var r = Receipt(x);
        x.RecordIamCommit(r);
        org.CompleteOwnershipTransfer(x.ActorId, next);
        x.MarkCompleted(org, old, next, [Direction], [Owner]);
        Assert.Equal(OwnershipTransferState.Completed, x.State);
        Assert.NotNull(x.CompletedAtUtc);
        Assert.Equal(3L, x.Version);
        var third = Member(org.Id, Guid.NewGuid(), Owner);
        org.CompleteOwnershipTransfer(x.TargetId, third);
        x.RecordIamCommit(r);
        x.MarkCompleted(org, old, next, [Direction], [Owner]);
        Assert.Equal(third.AuthGateUserId, org.OwnerUserId);
        Assert.Equal(3L, x.Version);
    }
}
