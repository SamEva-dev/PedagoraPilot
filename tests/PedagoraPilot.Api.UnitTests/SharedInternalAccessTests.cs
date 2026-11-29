using System.Net;
using System.Text;
using System.Text.Json;
using Itech.Security.AuthGate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PedagoraPilot.Infrastructure.Identity;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class SharedInternalAccessTests
{
    [Theory]
    [InlineData(true, "https://auth.example.invalid/internal/application-access/identity-status")]
    [InlineData(false, "http://legacy.example.invalid/internal/application-access/identity-status")]
    public async Task UsesOnlySelectedTransport(bool shared, string url)
    {
        var factory = new Factory(async (request, ct) =>
        {
            Assert.Equal(url, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new string('k', 32), request.Headers.GetValues("X-Internal-Api-Key").Single());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("test@example.invalid", json.RootElement.GetProperty("email").GetString());
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"existingActiveIdentity\":true}", Encoding.UTF8, "application/json") };
        });
        Assert.True(await Create(factory, shared).ExistingActiveIdentityAsync("test@example.invalid"));
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task SharedFailureNeverFallsBack()
    {
        var factory = new Factory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(factory, true).ExistingActiveIdentityAsync("test@example.invalid"));
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task RejectsInsecureSharedAuthorityBeforeSendingKey()
    {
        var factory = new Factory((_, _) => throw new InvalidOperationException("Unexpected request."));
        await Assert.ThrowsAsync<ArgumentException>(() => Create(factory, true, "http://auth.example.invalid/").ExistingActiveIdentityAsync("test@example.invalid"));
        Assert.Equal(0, factory.Calls);
    }

    private static AuthGateApplicationIdentityAccess Create(Factory factory, bool shared, string authority = "https://auth.example.invalid/")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthGate:UseSharedInternalAccess"] = shared.ToString(),
            ["AuthGate:InternalAccessAuthority"] = authority,
            ["AuthGate:BaseUrl"] = "http://legacy.example.invalid",
            ["AuthGate:InternalApplicationAccessApiKey"] = new string('k', 32)
        }).Build();
        return new(factory, config, new AuthGateServiceClient(factory, new AuthGateMachineTokenClient(factory, NullLogger<AuthGateMachineTokenClient>.Instance)));
    }

    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler((request, ct) => { Calls++; return send(request, ct); }));
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
