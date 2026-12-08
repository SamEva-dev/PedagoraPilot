using Microsoft.Extensions.Configuration;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class OwnershipTransferRecoveryCoordinatorTests
{
    private static OwnershipTransferIntent New(Guid? org = null, Guid? actor = null, string? app = null) =>
        OwnershipTransferIntent.Reserve(OwnershipTransferId.New(), app ?? OidcAccessDirectory.AppId,
            org ?? Guid.NewGuid(), actor ?? Guid.NewGuid(), Guid.NewGuid(), PedagoraPilotRoleCodes.OrganizationAdministrator,
            PedagoraPilotRoleCodes.Trainer, PedagoraPilotRoleCodes.OrganizationDirection);

    private static OwnershipTransferReceipt Receipt(OwnershipTransferIntent x) => new(x.Id.Value, x.AppId, x.OrganizationId,
        x.ActorId, x.TargetId, x.PreviousOwnerRole, x.ExpectedOwnerRole,
        new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero), "IamCommitted");

    private static OidcAccessDirectory.Directory Evidence(OwnershipTransferIntent x)
    {
        var next = new OidcAccessDirectory.Identity(x.TargetId, x.OrganizationId, "next@example.invalid", "New", "Owner",
            "Active", x.ExpectedOwnerRole, [PedagoraPilotPermissionCodes.Access.Manage,
                PedagoraPilotPermissionCodes.Access.PrivilegedManage, PedagoraPilotPermissionCodes.Organization.OwnershipTransfer],
            MembershipStatus: "Active");
        var previous = next with { UserId = x.ActorId, PrimaryRole = x.PreviousOwnerRole, Permissions = [] };
        return new(OidcAccessDirectory.AppId, OidcAccessDirectory.ApplicationCode, x.OrganizationId, next, [previous],
            [x.ExpectedOwnerRole, x.PreviousOwnerRole], 1, 1, 100, true, true);
    }

    private sealed class Steps(OwnershipTransferIntent intent) : IOwnershipTransferRecoverySteps
    {
        public OwnershipTransferIntent? Stored { get; set; } = intent;
        public bool Intact { get; set; } = true;
        public bool CanRecord { get; set; } = true;
        public bool CanComplete { get; set; } = true;
        public OwnershipTransferRemoteResult Remote { get; set; } = new(OwnershipTransferRemoteOutcome.ReceiptVerified, Receipt(intent));
        public OidcAccessDirectory.Directory? Live { get; set; } = Evidence(intent);
        public List<string> Calls { get; } = [];
        public List<OwnershipTransferId> Sent { get; } = [];
        public Task<OwnershipTransferIntent?> LoadAsync(Guid organizationId, OwnershipTransferId id, CancellationToken ct)
        { Calls.Add("load"); return Task.FromResult(Stored); }
        public Task<bool> ReservationIntactAsync(OwnershipTransferIntent item, CancellationToken ct)
        { Calls.Add("reservation"); return Task.FromResult(Intact); }
        public Task<OwnershipTransferRemoteResult> SendAsync(OwnershipTransferIntent item, CancellationToken ct)
        { Calls.Add("send"); Sent.Add(item.Id); return Task.FromResult(Remote); }
        public Task<bool> RecordReceiptAsync(OwnershipTransferIntent item, OwnershipTransferReceipt receipt, CancellationToken ct)
        {
            Calls.Add("record");
            if (CanRecord) Stored!.RecordIamCommit(receipt);
            return Task.FromResult(CanRecord);
        }
        public Task<OidcAccessDirectory.Directory?> ReadLiveAsync(OwnershipTransferIntent item, CancellationToken ct)
        { Calls.Add("live"); return Task.FromResult(Live); }
        public Task<OidcAccessDirectory.Directory?> ReadOriginalAsync(OwnershipTransferIntent item, CancellationToken ct)
        { Calls.Add("original"); return Task.FromResult(Live); }
        public Task<bool> RestoreAsync(OwnershipTransferIntent item, OwnershipTransferCancellation decision, OidcAccessDirectory.Directory evidence, CancellationToken ct)
        { Calls.Add("restore"); return Task.FromResult(CanComplete); }
        public Task<bool> CompleteAsync(OwnershipTransferIntent item, OidcAccessDirectory.Directory evidence, CancellationToken ct)
        { Calls.Add("complete"); return Task.FromResult(CanComplete); }
    }

    [Theory]
    [InlineData("valid", OwnershipTransferRecoveryOutcome.Cancelled)]
    [InlineData("wrong-tenant", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("missing-live", OwnershipTransferRecoveryOutcome.Pending)]
    [InlineData("wrong-role", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("write-failed", OwnershipTransferRecoveryOutcome.Pending)]
    public async Task Cancellation_requires_bound_decision_and_original_live_roles(string scenario, OwnershipTransferRecoveryOutcome expected)
    {
        var x = New();
        var decision = new OwnershipTransferCancellation(x.Id.Value, x.AppId, x.OrganizationId, x.ActorId, x.TargetId,
            x.ExpectedOwnerRole, x.ExpectedTargetRole, x.PreviousOwnerRole, DateTimeOffset.UtcNow, "IamCancelled");
        var live = Evidence(x);
        var original = live.Actor with { UserId = x.ActorId };
        var candidate = live.Items[0] with { UserId = x.TargetId, PrimaryRole = x.ExpectedTargetRole };
        var steps = new Steps(x) { Remote = new(OwnershipTransferRemoteOutcome.CancellationVerified, Cancellation:
            scenario == "wrong-tenant" ? decision with { OrganizationId = Guid.NewGuid() } : decision),
            Live = scenario == "missing-live" ? null : live with { Actor = original, Items = [scenario == "wrong-role" ? candidate with { PrimaryRole = x.ExpectedOwnerRole } : candidate] },
            CanComplete = scenario != "write-failed" };
        Assert.Equal(expected, await Resume(steps, x));
        Assert.DoesNotContain("complete", steps.Calls);
        Assert.DoesNotContain("record", steps.Calls);
        Assert.Equal(scenario is "valid" or "write-failed", steps.Calls.Contains("restore"));
    }

    private static Task<OwnershipTransferRecoveryOutcome> Resume(Steps steps, OwnershipTransferIntent x) =>
        new OwnershipTransferRecoveryCoordinator(steps).ResumeAsync(x.OrganizationId, x.Id, CancellationToken.None);

    [Theory]
    [InlineData("missing", OwnershipTransferRecoveryOutcome.Missing)]
    [InlineData("foreign-tenant", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("foreign-id", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("foreign-app", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("no-reservation", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    public async Task Never_sends_an_unbound_or_unreserved_operation(string scenario, OwnershipTransferRecoveryOutcome expected)
    {
        var x = New(app: scenario == "foreign-app" ? "another-app" : null);
        var steps = new Steps(x);
        if (scenario == "missing") steps.Stored = null;
        if (scenario == "foreign-tenant") steps.Stored = New();
        if (scenario == "foreign-id") steps.Stored = New(x.OrganizationId, x.ActorId);
        if (scenario == "no-reservation") steps.Intact = false;
        Assert.Equal(expected, await Resume(steps, x));
        Assert.Empty(steps.Sent);
        Assert.DoesNotContain("complete", steps.Calls);
    }

    [Theory]
    [InlineData(OwnershipTransferRemoteOutcome.NotSent, OwnershipTransferRecoveryOutcome.Pending)]
    [InlineData(OwnershipTransferRemoteOutcome.Pending, OwnershipTransferRecoveryOutcome.Pending)]
    [InlineData(OwnershipTransferRemoteOutcome.ReviewRequired, OwnershipTransferRecoveryOutcome.ReviewRequired)]
    public async Task Ambiguous_or_refused_IAM_result_keeps_reservation(OwnershipTransferRemoteOutcome remote, OwnershipTransferRecoveryOutcome expected)
    {
        var x = New(); var steps = new Steps(x) { Remote = new(remote) };
        Assert.Equal(expected, await Resume(steps, x));
        Assert.Equal(OwnershipTransferState.Reserved, x.State);
        Assert.DoesNotContain("record", steps.Calls);
        Assert.DoesNotContain("complete", steps.Calls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("foreign")]
    public async Task Unbound_receipt_is_not_persisted(string scenario)
    {
        var x = New(); var steps = new Steps(x) { Remote = new(OwnershipTransferRemoteOutcome.ReceiptVerified,
            scenario == "null" ? null : Receipt(x) with { OrganizationId = Guid.NewGuid() }) };
        Assert.Equal(OwnershipTransferRecoveryOutcome.ReviewRequired, await Resume(steps, x));
        Assert.DoesNotContain("record", steps.Calls);
        Assert.DoesNotContain("complete", steps.Calls);
    }

    [Fact]
    public async Task Successful_path_records_then_reloads_then_checks_live_IAM()
    {
        var x = New(); var steps = new Steps(x);
        Assert.Equal(OwnershipTransferRecoveryOutcome.Completed, await Resume(steps, x));
        Assert.Equal(new[] { "load", "reservation", "send", "record", "load", "reservation", "live", "complete" }, steps.Calls);
    }

    [Fact]
    public async Task Lost_response_replays_same_operation_and_never_uses_a_new_id()
    {
        var x = New(); var steps = new Steps(x) { Remote = new(OwnershipTransferRemoteOutcome.Pending) };
        Assert.Equal(OwnershipTransferRecoveryOutcome.Pending, await Resume(steps, x));
        Assert.Equal(OwnershipTransferState.Reserved, x.State);
        steps.Remote = new(OwnershipTransferRemoteOutcome.ReceiptVerified, Receipt(x));
        Assert.Equal(OwnershipTransferRecoveryOutcome.Completed, await Resume(steps, x));
        Assert.Equal(new[] { x.Id, x.Id }, steps.Sent);
    }

    [Fact]
    public async Task Restart_after_local_receipt_does_not_send_IAM_mutation_again()
    {
        var x = New(); x.RecordIamCommit(Receipt(x)); var steps = new Steps(x);
        Assert.Equal(OwnershipTransferRecoveryOutcome.Completed, await Resume(steps, x));
        Assert.Empty(steps.Sent);
        Assert.DoesNotContain("record", steps.Calls);
        Assert.Contains("live", steps.Calls);
    }

    [Fact]
    public async Task Local_receipt_failure_never_finalizes_and_replay_uses_original_id()
    {
        var x = New(); var steps = new Steps(x) { CanRecord = false };
        Assert.Equal(OwnershipTransferRecoveryOutcome.Pending, await Resume(steps, x));
        Assert.DoesNotContain("live", steps.Calls);
        steps.CanRecord = true;
        Assert.Equal(OwnershipTransferRecoveryOutcome.Completed, await Resume(steps, x));
        Assert.Equal(new[] { x.Id, x.Id }, steps.Sent);
    }

    [Theory]
    [InlineData("unavailable", OwnershipTransferRecoveryOutcome.Pending)]
    [InlineData("wrong-actor", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("wrong-role", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    [InlineData("wrong-tenant", OwnershipTransferRecoveryOutcome.ReviewRequired)]
    public async Task Historical_receipt_without_current_evidence_never_finalizes(string scenario, OwnershipTransferRecoveryOutcome expected)
    {
        var x = New(); x.RecordIamCommit(Receipt(x)); var steps = new Steps(x);
        var live = Evidence(x);
        steps.Live = scenario switch {
            "unavailable" => null,
            "wrong-actor" => live with { Actor = live.Actor with { UserId = x.ActorId } },
            "wrong-role" => live with { Items = [live.Items[0] with { PrimaryRole = x.ExpectedOwnerRole }] },
            _ => live with { OrganizationId = Guid.NewGuid() }
        };
        Assert.Equal(expected, await Resume(steps, x));
        Assert.Empty(steps.Sent);
        Assert.DoesNotContain("complete", steps.Calls);
        Assert.Equal(OwnershipTransferState.IamCommitted, x.State);
    }

    [Fact]
    public async Task Failed_finalization_is_not_reported_as_completed()
    {
        var x = New(); x.RecordIamCommit(Receipt(x)); var steps = new Steps(x) { CanComplete = false };
        Assert.Equal(OwnershipTransferRecoveryOutcome.Pending, await Resume(steps, x));
        Assert.Equal(OwnershipTransferState.IamCommitted, x.State);
        Assert.Empty(steps.Sent);
    }

    [Fact]
    public async Task Completed_operation_is_historical_and_never_mutated_again()
    {
        var org = Organization.Provision(Guid.NewGuid(), "OWN-C4-TEST", "Ownership test", "FR", "contact@example.invalid", null);
        var x = New(org.Id, org.OwnerUserId);
        var previous = OrganizationMember.Create(org.Id, x.ActorId, "old@example.invalid", "Old", "Owner");
        var next = OrganizationMember.Create(org.Id, x.TargetId, "next@example.invalid", "New", "Owner");
        previous.ReserveOwnershipTransfer(x); next.ReserveOwnershipTransfer(x);
        x.RecordIamCommit(Receipt(x)); previous.CompleteOwnershipTransferReservation(x); next.CompleteOwnershipTransferReservation(x);
        org.CompleteOwnershipTransfer(x.ActorId, next);
        x.MarkCompleted(org, previous, next, [x.PreviousOwnerRole], [x.ExpectedOwnerRole]);
        var steps = new Steps(x);
        Assert.Equal(OwnershipTransferRecoveryOutcome.Completed, await Resume(steps, x));
        Assert.Equal(new[] { "load" }, steps.Calls);
    }

    [Theory]
    [InlineData("Production", true, false)]
    [InlineData("Development", true, false)]
    [InlineData("Staging", false, false)]
    [InlineData("Staging", true, true)]
    public void Recovery_requires_explicit_staging_flag_and_new_initiation_remains_locked(string env, bool enabled, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["OwnershipTransfer:EnableRecovery"] = enabled.ToString(), ["OwnershipTransfer:EnableInitiation"] = "true",
            ["AuthGate:EnableGuardedOwnershipTransfers"] = "true", ["AuthGate:EnableGuardedRoleWrites"] = "true",
            ["AuthGate:EnableGuardedStatusWrites"] = "true", ["AuthGate:EnableGuardedPermissionWrites"] = "true",
            ["OidcApi:Enabled"] = "true", ["OidcApi:BusinessEnforcementEnabled"] = "true",
            ["AuthGate:InternalPermissionWriteAuthority"] = "https://identity.example.invalid/",
            ["AuthGate:InternalPermissionWriteApiKey"] = new string('k', 40)
        }).Build();
        Assert.Equal(expected, OwnershipTransferWorkflowGate.RecoveryEnabled(config, env));
        Assert.False(OwnershipTransferWorkflowGate.InitiationEnabled(config, env));
    }
}
