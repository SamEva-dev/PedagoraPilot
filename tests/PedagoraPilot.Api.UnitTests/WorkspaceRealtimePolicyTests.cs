using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Api.Hubs;
using PedagoraPilot.Application.Common.Realtime;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class WorkspaceRealtimePolicyTests
{
    [Theory]
    [InlineData(true, false, true, true, null, null, null, false, true)]
    [InlineData(true, true, true, true, "Active", null, null, false, true)]
    [InlineData(true, true, true, false, "OwnershipTransferPending", null, null, true, false)]
    [InlineData(true, true, true, true, "OwnershipTransferPending", null, null, true, false)]
    [InlineData(true, true, true, false, "Suspended", null, null, true, false)]
    [InlineData(true, false, true, true, "Revoked", null, null, false, false)]
    [InlineData(true, false, true, true, "Active", "old", "new", false, false)]
    [InlineData(true, false, true, true, "Active", "old", null, false, false)]
    [InlineData(false, true, true, true, "Active", null, null, true, false)]
    [InlineData(true, true, false, false, null, null, null, true, true)]
    [InlineData(true, true, false, false, null, null, null, false, false)]
    [InlineData(true, false, false, false, null, null, null, true, false)]
    public void Membership_cannot_be_bypassed_by_old_ownership(bool org, bool owner, bool exists,
        bool active, string? lifecycle, string? from, string? to, bool legacyFallback, bool expected) =>
        Assert.Equal(expected, WorkspaceRealtimePolicy.CanConnect(org, owner, exists, active, lifecycle, from, to, legacyFallback));

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Both_business_modes_require_the_same_unambiguous_tenant_and_subject(string mode)
    {
        var subject = Guid.NewGuid(); var org = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", subject.ToString("D")), new Claim(ClaimTypes.NameIdentifier, subject.ToString("D")),
            new Claim("organization_id", org.ToString("D")), new Claim("org_id", org.ToString("D"))
        }, mode));
        Assert.True(WorkspaceRealtimePolicy.TryReadSubject(principal, out var actualSubject));
        Assert.True(WorkspaceRealtimePolicy.TryReadOrganization(principal, out var actualOrg));
        Assert.Equal(subject, actualSubject); Assert.Equal(org, actualOrg);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("org_id", Guid.NewGuid().ToString("D")));
        Assert.False(WorkspaceRealtimePolicy.TryReadOrganization(principal, out _));
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("sub", Guid.NewGuid().ToString("D")));
        Assert.False(WorkspaceRealtimePolicy.TryReadSubject(principal, out _));
    }

    [Fact]
    public void Anonymous_empty_and_malformed_claims_never_select_a_workspace()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("org_id", Guid.NewGuid().ToString()) }));
        Assert.False(WorkspaceRealtimePolicy.TryReadOrganization(anonymous, out _));
        var malformed = new ClaimsPrincipal(new ClaimsIdentity(new[]
        { new Claim("sub", Guid.Empty.ToString()), new Claim("org_id", "bad") }, "Bearer"));
        Assert.False(WorkspaceRealtimePolicy.TryReadSubject(malformed, out _));
        Assert.False(WorkspaceRealtimePolicy.TryReadOrganization(malformed, out _));
    }

    [Theory]
    [InlineData("Bearer abc", "", null, "abc")]
    [InlineData(null, "?access_token=abc", null, "abc")]
    [InlineData("Bearer abc", "?access_token=abc", "abc", "abc")]
    [InlineData("Bearer abc", "?access_token=xyz", null, null)]
    [InlineData(null, "?access_token=abc&access_token=abc", null, null)]
    [InlineData("Bearer abc", "", "other", null)]
    [InlineData("Basic abc", "?access_token=abc", null, null)]
    [InlineData(null, "?access_token=", null, null)]
    [InlineData(null, "?access_token=a%20b", null, null)]
    [InlineData("Bearer abc,def", "", null, null)]
    [InlineData(null, "", "abc", null)]
    public void Connection_credential_must_match_the_validated_ticket(string? header, string query,
        string? saved, string? expected)
    {
        var context = new DefaultHttpContext();
        if (header is not null) context.Request.Headers.Authorization = header;
        context.Request.QueryString = new QueryString(query);
        Assert.Equal(expected, WorkspaceRealtimePolicy.ReadValidatedCredential(context.Request, saved));
    }

    [Fact]
    public void Duplicate_authorization_headers_are_rejected()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues(new[] { "Bearer abc", "Bearer abc" });
        Assert.Null(WorkspaceRealtimePolicy.ReadValidatedCredential(context.Request, null));
    }

    private static WorkspaceRealtimeSnapshot Snapshot() => new(Guid.NewGuid(), 7, true,
        ["Owner"], ["read", "write"], ["write"], ["scope"], ["read", "write", "scope"]);

    [Fact]
    public void Fast_reservation_and_restoration_still_invalidates_old_connection()
    {
        var old = Snapshot();
        Assert.False(old.Matches(old with { MemberVersion = 9 }));
        Assert.False(old.Matches(old with { MemberId = Guid.NewGuid() }));
        Assert.False(old.Matches(old with { IsOwner = false }));
        Assert.False(old.Matches(old with { MemberId = null, MemberVersion = null }));
    }

    [Fact]
    public void Any_role_grant_override_or_scope_change_requires_a_new_connection()
    {
        var old = Snapshot();
        Assert.False(old.Matches(old with { Roles = ["Trainer"] }));
        Assert.False(old.Matches(old with { Grants = ["read"] }));
        Assert.False(old.Matches(old with { ExplicitAllows = [] }));
        Assert.False(old.Matches(old with { AuthorityScopes = ["other"] }));
        Assert.False(old.Matches(old with { EffectivePermissions = ["read", "write"] }));
        Assert.True(old.Matches(old with { Grants = ["WRITE", "READ"], EffectivePermissions = ["scope", "write", "read"] }));
    }

    [Fact]
    public void Organization_group_receives_only_invalidation_metadata_never_invitation_token_or_email()
    {
        var notification = new RealtimeDomainEventNotification(Guid.NewGuid(), Guid.NewGuid(),
            "pedagora.access.invitation.created.v1", DateTime.UtcNow,
            "{\"Token\":\"secret-invitation-token\",\"RecipientEmail\":\"fixture@example.invalid\"}");
        var wire = JsonSerializer.SerializeToElement(WorkspaceRealtimeInvalidation.From(notification),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(notification.EventId, wire.GetProperty("eventId").GetGuid());
        Assert.Equal(notification.TypeKey, wire.GetProperty("typeKey").GetString());
        Assert.Equal(notification.OccurredOnUtc, wire.GetProperty("occurredOnUtc").GetDateTime());
        Assert.Equal(JsonValueKind.Null, wire.GetProperty("payload").ValueKind);
        Assert.Equal(new[] { "eventId", "occurredOnUtc", "payload", "typeKey" },
            wire.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("secret-invitation-token", wire.GetRawText());
        Assert.DoesNotContain("fixture@example.invalid", wire.GetRawText());
    }
}
