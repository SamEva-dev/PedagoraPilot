using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class GuardedOwnershipTransferClientTests
{
    private static readonly string Key = new('k', 40);
    private static IConfiguration Config(string? disabled = null, string authority = "https://identity.example.invalid/", string? key = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["AuthGate:EnableGuardedOwnershipTransfers"] = "true",
            ["AuthGate:EnableGuardedRoleWrites"] = "true",
            ["AuthGate:EnableGuardedStatusWrites"] = "true",
            ["AuthGate:EnableGuardedPermissionWrites"] = "true",
            ["OidcApi:Enabled"] = "true", ["OidcApi:BusinessEnforcementEnabled"] = "true",
            ["AuthGate:InternalPermissionWriteAuthority"] = authority,
            ["AuthGate:InternalPermissionWriteApiKey"] = key ?? Key,
            ["AuthGate:InternalApplicationAccessApiKey"] = new string('g', 40)
        };
        if (disabled is not null) values[disabled] = "false";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static OwnershipTransferIntent New(string? app = null, string? targetRole = null, string? previousRole = null) =>
        OwnershipTransferIntent.Reserve(OwnershipTransferId.New(), app ?? OidcAccessDirectory.AppId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            PedagoraPilotRoleCodes.OrganizationAdministrator, targetRole ?? PedagoraPilotRoleCodes.Trainer,
            previousRole ?? PedagoraPilotRoleCodes.OrganizationDirection);

    private static OwnershipTransferReceipt Receipt(OwnershipTransferIntent x) => new(x.Id.Value, x.AppId, x.OrganizationId,
        x.ActorId, x.TargetId, x.PreviousOwnerRole, x.ExpectedOwnerRole, DateTimeOffset.UtcNow, "IamCommitted");
    private static HttpResponseMessage Reply(OwnershipTransferReceipt r) => new(HttpStatusCode.OK) { Content = JsonContent.Create(r) };

    [Theory]
    [InlineData("AuthGate:EnableGuardedOwnershipTransfers")]
    [InlineData("AuthGate:EnableGuardedRoleWrites")]
    [InlineData("AuthGate:EnableGuardedStatusWrites")]
    [InlineData("AuthGate:EnableGuardedPermissionWrites")]
    [InlineData("OidcApi:Enabled")]
    [InlineData("OidcApi:BusinessEnforcementEnabled")]
    public async Task Each_guard_is_required(string disabled)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("Must not send"));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(disabled), New(), CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.NotSent, result.Outcome);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("http://identity.example.invalid/")]
    [InlineData("https://user@identity.example.invalid/")]
    [InlineData("https://identity.example.invalid/path")]
    [InlineData("https://identity.example.invalid/?query=true")]
    [InlineData("https://identity.example.invalid/#fragment")]
    public async Task Invalid_authority_cannot_receive_key(string authority)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("Must not send"));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(authority: authority), New(), CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.NotSent, result.Outcome);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("kkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkk kkkkkkkk")]
    public async Task No_fallback_to_global_key(string key)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("Must not send"));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(key: key), New(), CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.NotSent, result.Outcome);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("role")]
    [InlineData("previous")]
    [InlineData("case")]
    [InlineData("committed")]
    public async Task Noncanonical_or_already_committed_intent_is_not_sent(string invalid)
    {
        var x = invalid switch
        {
            "app" => New(app: "another-app"),
            "role" => New(targetRole: "PedagoraPilot.SiteDirection"),
            "previous" => New(previousRole: PedagoraPilotRoleCodes.Trainer),
            "case" => New(targetRole: PedagoraPilotRoleCodes.Trainer.ToLowerInvariant()),
            _ => New()
        };
        if (invalid == "committed") x.RecordIamCommit(Receipt(x));
        var factory = new Factory(_ => throw new InvalidOperationException("Must not send"));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.NotSent, result.Outcome);
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task Retry_uses_exact_same_operation_and_payload_and_no_browser_credentials()
    {
        var x = New();
        var receipt = Receipt(x);
        var payloads = new List<string>();
        var factory = new Factory(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("https://identity.example.invalid/internal/application-access/ownership-transfers", req.RequestUri!.AbsoluteUri);
            Assert.Null(req.Headers.Authorization);
            Assert.False(req.Headers.Contains("X-Workspace-Id"));
            Assert.False(req.Headers.Contains("Cookie"));
            Assert.Equal(Key, req.Headers.GetValues("X-Internal-Api-Key").Single());
            var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonContent>(req.Content).Value);
            Assert.Equal(x.Id.Value, json.GetProperty("operationId").GetGuid());
            Assert.Equal(x.OrganizationId, json.GetProperty("organizationId").GetGuid());
            Assert.Equal(x.ActorId, json.GetProperty("actorId").GetGuid());
            Assert.Equal(x.TargetId, json.GetProperty("targetId").GetGuid());
            Assert.Equal(x.ExpectedTargetRole, json.GetProperty("expectedTargetRole").GetString());
            payloads.Add(json.GetRawText());
            if (payloads.Count == 1) throw new HttpRequestException("Lost response");
            return Reply(receipt);
        });
        var first = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.Pending, first.Outcome);
        Assert.Equal(1, factory.Calls); // no automatic mutation retry
        Assert.Equal(OwnershipTransferState.Reserved, x.State);
        var second = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.ReceiptVerified, second.Outcome);
        Assert.Equal(receipt, second.Receipt);
        Assert.Equal(payloads[0], payloads[1]);
        Assert.Equal(2, factory.Calls);
        Assert.Equal(OwnershipTransferState.Reserved, x.State); // caller must persist receipt
    }

    [Theory]
    [InlineData(400, OwnershipTransferRemoteOutcome.ReviewRequired)]
    [InlineData(401, OwnershipTransferRemoteOutcome.ReviewRequired)]
    [InlineData(403, OwnershipTransferRemoteOutcome.ReviewRequired)]
    [InlineData(409, OwnershipTransferRemoteOutcome.ReviewRequired)]
    [InlineData(204, OwnershipTransferRemoteOutcome.Pending)]
    [InlineData(302, OwnershipTransferRemoteOutcome.Pending)]
    [InlineData(500, OwnershipTransferRemoteOutcome.Pending)]
    [InlineData(503, OwnershipTransferRemoteOutcome.Pending)]
    public async Task Non_200_never_proves_commit_or_safe_rollback(int status, OwnershipTransferRemoteOutcome expected)
    {
        var x = New();
        var factory = new Factory(_ => new HttpResponseMessage((HttpStatusCode)status));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Receipt);
        Assert.Null(result.Cancellation);
        Assert.Equal(OwnershipTransferState.Reserved, x.State);
        Assert.Equal(status == 409 ? 2 : 1, factory.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflict_uses_terminal_arbitration_with_the_exact_same_binding(bool cancelled)
    {
        var x = New();
        var receipt = Receipt(x);
        var decision = new OwnershipTransferCancellation(x.Id.Value, x.AppId, x.OrganizationId,
            x.ActorId, x.TargetId, x.ExpectedOwnerRole, x.ExpectedTargetRole, x.PreviousOwnerRole,
            DateTimeOffset.UtcNow, "IamCancelled");
        var requests = new List<string>();
        var factory = new Factory(req =>
        {
            var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonContent>(req.Content).Value);
            requests.Add(json.GetRawText());
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Null(req.Headers.Authorization);
            if (requests.Count == 1)
            {
                Assert.EndsWith("/ownership-transfers", req.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }
            Assert.EndsWith("/ownership-transfers/cancel", req.RequestUri!.AbsolutePath);
            return cancelled ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(decision) } : Reply(receipt);
        });
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(2, factory.Calls);
        Assert.Equal(requests[0], requests[1]);
        Assert.Equal(cancelled ? OwnershipTransferRemoteOutcome.CancellationVerified : OwnershipTransferRemoteOutcome.ReceiptVerified, result.Outcome);
        Assert.Equal(cancelled ? decision : null, result.Cancellation);
        Assert.Equal(cancelled ? null : receipt, result.Receipt);
        Assert.Equal(OwnershipTransferState.Reserved, x.State); // no local restoration in the transport
    }

    [Theory]
    [InlineData("{}")] [InlineData("not-json")] [InlineData("[]")]
    [InlineData("{\"operationId\":null}")]
    [InlineData("{\"operationId\":\"11111111-1111-1111-1111-111111111111\",\"OperationId\":\"22222222-2222-2222-2222-222222222222\"}")]
    public async Task Malformed_receipt_requires_review(string json)
    {
        var factory = new Factory(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), New(), CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.ReviewRequired, result.Outcome);
        Assert.Null(result.Receipt);
    }

    [Fact]
    public async Task Foreign_receipt_requires_review()
    {
        var x = New();
        var factory = new Factory(_ => Reply(Receipt(x) with { OrganizationId = Guid.NewGuid() }));
        var result = await GuardedOwnershipTransferClient.SendAsync(factory, Config(), x, CancellationToken.None);
        Assert.Equal(OwnershipTransferRemoteOutcome.ReviewRequired, result.Outcome);
        Assert.Null(result.Receipt);
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("AuthGateAccessDirectory", name);
            return new(new Handler(request => { Calls++; return send(request); }));
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
