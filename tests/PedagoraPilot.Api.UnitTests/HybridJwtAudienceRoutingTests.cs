using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Extensions;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class HybridJwtAudienceRoutingTests
{
    private const string Oidc = "api://pedagora-pilot";
    private const string Legacy = "PedagoraPilot";

    [Theory]
    [InlineData(Oidc, true)]
    [InlineData(Legacy, false)]
    [InlineData("api://mobione", false)]
    [InlineData("API://pedagora-pilot", false)]
    public void Only_exact_oidc_audience_is_a_routing_hint(string audience, bool expected)
    {
        var token = new JwtSecurityToken(audience: audience);
        Assert.Equal(expected, AuthGateJwtBearerOptionsConfigurator.IsExclusiveOidcAudience(token, Oidc, Legacy));
    }

    [Fact]
    public void Missing_or_ambiguous_audiences_are_not_routed()
    {
        var multiple = new JwtSecurityToken(new JwtHeader(), new JwtPayload { ["aud"] = new[] { Oidc, Legacy } });
        Assert.False(AuthGateJwtBearerOptionsConfigurator.IsExclusiveOidcAudience(multiple, Oidc, Legacy));
        Assert.False(AuthGateJwtBearerOptionsConfigurator.IsExclusiveOidcAudience(new JwtSecurityToken(), Oidc, Legacy));
        Assert.False(AuthGateJwtBearerOptionsConfigurator.IsExclusiveOidcAudience(new JwtSecurityToken(audience: Oidc), null, Legacy));
        Assert.False(AuthGateJwtBearerOptionsConfigurator.IsExclusiveOidcAudience(new JwtSecurityToken(audience: Legacy), Legacy, Legacy));
    }

    private static ServiceProvider Provider()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthGate:BaseUrl"] = "https://auth.example.invalid/",
            ["AuthGate:Issuer"] = "legacy-issuer",
            ["AuthGate:Audience"] = Legacy,
            ["OidcApi:Enabled"] = "true",
            ["OidcApi:UseSharedAuthGate"] = "true",
            ["OidcApi:Issuer"] = "https://auth.example.invalid/",
            ["OidcApi:Audience"] = Oidc,
            ["OidcApi:ClientId"] = "pedagora-pilot-web"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddPedagoraAuthentication(config);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("/api/v1/programs", false)]
    [InlineData("/api/v1/me/workspace", false)]
    [InlineData("/hubs/notifications/negotiate", false)]
    [InlineData("/hubs/notifications", true)]
    public async Task Legacy_handler_skips_oidc_without_authenticating(string path, bool query)
    {
        using var provider = Provider();
        var options = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("Bearer");
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(audience: Oidc));
        if (query) http.Request.QueryString = QueryString.Create("access_token", token);
        else http.Request.Headers.Authorization = "Bearer " + token;
        var context = new MessageReceivedContext(http, new AuthenticationScheme("Bearer", null, typeof(JwtBearerHandler)), options);
        await options.Events.MessageReceived(context);
        Assert.NotNull(context.Result);
        Assert.True(context.Result!.None);
        Assert.False(context.Result.Succeeded);
        Assert.False(http.User.Identity?.IsAuthenticated == true);
    }

    [Fact]
    public async Task Default_scheme_and_strict_validation_are_preserved()
    {
        using var provider = Provider();
        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Equal("Bearer", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        var monitor = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        foreach (var (scheme, audience) in new[] { ("Bearer", Legacy), ("AuthGateOidc", Oidc) })
        {
            var validation = monitor.Get(scheme).TokenValidationParameters;
            Assert.True(validation.ValidateAudience);
            Assert.True(validation.ValidateIssuer);
            Assert.True(validation.ValidateIssuerSigningKey);
            Assert.True(validation.ValidateLifetime);
            Assert.Equal(audience, validation.ValidAudience);
        }
    }
}
