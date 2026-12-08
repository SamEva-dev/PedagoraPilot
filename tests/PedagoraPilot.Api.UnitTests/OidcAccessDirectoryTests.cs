using System.Net;
using System.Net.Http.Json;
using Itech.Security.AuthGate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class OidcAccessDirectoryTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Actor = Guid.NewGuid();
    private static OidcAccessDirectory.Directory Valid()
    {
        var actor = new OidcAccessDirectory.Identity(Actor, Org, "actor@example.invalid", "A", "B", "Active",
            PedagoraPilotRoleCodes.OrganizationAdministrator, [PedagoraPilotPermissionCodes.Access.Manage]);
        return new(OidcAccessDirectory.AppId, OidcAccessDirectory.ApplicationCode, Org, actor, [actor], [actor.PrimaryRole], 1, 1, 100);
    }

    [Fact]
    public void ManagerWithEffectivePermissionCanRead() => Assert.True(OidcAccessDirectory.CanRead(Valid(), Org, Actor));

    [Theory]
    [InlineData("foreign-actor")]
    [InlineData("foreign-tenant")]
    [InlineData("foreign-app")]
    [InlineData("foreign-row")]
    [InlineData("duplicate-row")]
    [InlineData("suspended")]
    [InlineData("no-permission")]
    [InlineData("not-manager")]
    public void DeniesInvalidOrUnauthorizedDirectory(string scenario)
    {
        var d = Valid();
        d = scenario switch
        {
            "foreign-actor" => d with { Actor = d.Actor with { UserId = Guid.NewGuid() } },
            "foreign-tenant" => d with { OrganizationId = Guid.NewGuid() },
            "foreign-app" => d with { AppId = "other-app" },
            "foreign-row" => d with { Items = [d.Actor with { OrganizationId = Guid.NewGuid() }] },
            "duplicate-row" => d with { Items = [d.Actor, d.Actor], TotalCount = 2 },
            "suspended" => d with { Actor = d.Actor with { Status = "Suspended" } },
            "no-permission" => d with { Actor = d.Actor with { Permissions = [] } },
            "not-manager" => d with { Actor = d.Actor with { PrimaryRole = PedagoraPilotRoleCodes.Student } },
            _ => throw new ArgumentException(nameof(scenario))
        };
        Assert.False(OidcAccessDirectory.CanRead(d, Org, Actor));
    }

    [Theory]
    [InlineData("0", "100")]
    [InlineData("1", "101")]
    [InlineData("2147483647", "100")]
    public void InvalidPaginationRejected(string p, string s) => Assert.False(OidcAccessDirectory.TryReadPage(
        new QueryCollection(new Dictionary<string, StringValues> { ["page"] = p, ["pageSize"] = s }), out _, out _, out _));

    [Fact]
    public void PermissionGroupsReflectActualGrants()
    {
        var groups = OidcAccessDirectory.GroupPermissions([PedagoraPilotPermissionCodes.Learners.View]);
        Assert.True(groups.Single(g => g.Key == "students").Enabled);
        Assert.False(groups.Single(g => g.Key == "administration").Enabled);
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 200)]
    [InlineData(true, 401)]
    [InlineData(false, 403)]
    [InlineData(true, 503)]
    public async Task InternalTransportNeverForwardsUserBearerOrFallsBack(bool shared, int status)
    {
        var factory = new Factory(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Workspace-Id"));
            Assert.Equal(new string('k', 32), request.Headers.GetValues("X-Internal-Api-Key").Single());
            Assert.Equal("/internal/application-access/users", request.RequestUri!.AbsolutePath);
            Assert.Contains($"organizationId={Org:D}", request.RequestUri.Query);
            Assert.Contains($"actorId={Actor:D}", request.RequestUri.Query);
            Assert.Contains("includeAuthorization=true", request.RequestUri.Query);
            Assert.Contains("search=a%26b", request.RequestUri.Query);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = JsonContent.Create(Valid()) };
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthGate:UseSharedInternalAccess"] = shared.ToString(),
            ["AuthGate:InternalAccessAuthority"] = "https://identity.example.invalid/",
            ["AuthGate:BaseUrl"] = "https://identity.example.invalid/",
            ["AuthGate:InternalApplicationAccessApiKey"] = new string('k', 32)
        }).Build();
        var client = new AuthGateServiceClient(factory, new AuthGateMachineTokenClient(factory, NullLogger<AuthGateMachineTokenClient>.Instance));
        var result = await OidcAccessDirectory.ReadAsync(factory, config, client, Org, Actor, 1, 100, "a&b", CancellationToken.None);
        Assert.Equal(status == 200, result is not null);
        Assert.Equal(1, factory.Calls);
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(request => { Calls++; return send(request); }));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(send(request));
    }
}
