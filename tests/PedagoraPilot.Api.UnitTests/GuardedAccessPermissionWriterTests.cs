using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class GuardedAccessPermissionWriterTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly string Key = new('k', 40);
    private static IConfiguration Config(string authority = "https://identity.example.invalid/", bool enabled = true, bool b2 = true)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthGate:EnableGuardedPermissionWrites"] = enabled.ToString(),
            ["AuthGate:EnableGuardedRoleWrites"] = "true", ["AuthGate:EnableGuardedStatusWrites"] = b2.ToString(),
            ["AuthGate:InternalPermissionWriteAuthority"] = authority, ["AuthGate:InternalPermissionWriteApiKey"] = Key
        }).Build();

    [Theory]
    [InlineData("administration")]
    [InlineData("reports")]
    [InlineData("certification")]
    [InlineData("access.manage")]
    [InlineData("scope.organization")]
    public void PrivilegedGroupsAreNotWritable(string group) => Assert.Empty(GuardedAccessPermissionWriter.Codes(group));

    [Fact]
    public void FeatureRequiresBothEarlierGuards()
    {
        Assert.True(GuardedAccessPermissionWriter.Ready(Config()));
        Assert.False(GuardedAccessPermissionWriter.Ready(Config(enabled: false)));
        Assert.False(GuardedAccessPermissionWriter.Ready(Config(b2: false)));
    }

    [Theory]
    [InlineData(204, 204)]
    [InlineData(401, 503)]
    [InlineData(403, 503)]
    [InlineData(409, 409)]
    [InlineData(500, 503)]
    public async Task DedicatedTransportDoesNotForwardBearerOrRetry(int upstream, int expected)
    {
        var factory = new Factory(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/internal/application-access/permission-overrides", request.RequestUri!.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Workspace-Id"));
            Assert.Equal(Key, request.Headers.GetValues("X-Internal-Api-Key").Single());
            var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonContent>(request.Content).Value);
            Assert.Equal(Org, json.GetProperty("organizationId").GetGuid());
            Assert.Equal(Actor, json.GetProperty("actorId").GetGuid());
            Assert.Equal(Target, json.GetProperty("userId").GetGuid());
            Assert.False(json.GetProperty("enabled").GetBoolean());
            Assert.Contains(PedagoraPilotPermissionCodes.Documents.View, json.GetProperty("codes").EnumerateArray().Select(x => x.GetString()));
            return new HttpResponseMessage((HttpStatusCode)upstream);
        });
        var result = await GuardedAccessPermissionWriter.WriteAsync(factory, Config(), Org, Actor, Target,
            PedagoraPilotRoleCodes.Trainer, "documents", [PedagoraPilotPermissionCodes.Documents.View], false, CancellationToken.None);
        Assert.Equal(expected, (int)result);
        Assert.Equal(1, factory.Calls);
    }

    [Theory]
    [InlineData("http://identity.example.invalid/")]
    [InlineData("https://user@identity.example.invalid/")]
    [InlineData("https://identity.example.invalid/some-path")]
    public async Task InvalidAuthorityCannotSendCredential(string authority)
    {
        var factory = new Factory(_ => throw new InvalidOperationException("Must not send"));
        var result = await GuardedAccessPermissionWriter.WriteAsync(factory, Config(authority), Org, Actor, Target,
            PedagoraPilotRoleCodes.Trainer, "documents", [], true, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("self", false)]
    [InlineData("foreign", false)]
    [InlineData("suspended", false)]
    [InlineData("privileged", false)]
    [InlineData("missing-right", false)]
    public void WriteRequiresValidDirectoryAndOrdinaryTarget(string test, bool allowed)
    {
        var actor = new OidcAccessDirectory.Identity(Actor, Org, "actor@example.invalid", "A", "B", "Active",
            PedagoraPilotRoleCodes.OrganizationAdministrator, [PedagoraPilotPermissionCodes.Access.Manage, PedagoraPilotPermissionCodes.Access.PrivilegedManage]);
        var target = actor with { UserId = Target, PrimaryRole = PedagoraPilotRoleCodes.Trainer, MembershipStatus = "Active" };
        if (test == "foreign") target = target with { OrganizationId = Guid.NewGuid() };
        if (test == "suspended") target = target with { Status = "Suspended" };
        if (test == "privileged") target = target with { PrimaryRole = PedagoraPilotRoleCodes.OrganizationAdministrator };
        if (test == "missing-right") actor = actor with { Permissions = [PedagoraPilotPermissionCodes.Access.Manage] };
        var d = new OidcAccessDirectory.Directory(OidcAccessDirectory.AppId, OidcAccessDirectory.ApplicationCode, Org,
            actor, [target], [actor.PrimaryRole, target.PrimaryRole], 1, 1, 100);
        Assert.Equal(allowed, GuardedAccessPermissionWriter.CanWrite(d, Org, Actor, test == "self" ? Actor : Target));
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(request => { Calls++; return send(request); }));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
