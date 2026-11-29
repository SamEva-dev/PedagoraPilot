using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PedagoraPilot.Api.Extensions;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class SharedOidcPilotTests
{
    private static IConfiguration Config(bool enabled = true, bool shared = true, string? client = "pedagora-pilot-web", string audience = "api://pedagora-pilot") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuthGate:BaseUrl"] = "https://auth.example.invalid/",
            ["AuthGate:Issuer"] = "legacy-issuer",
            ["AuthGate:Audience"] = "PedagoraPilot",
            ["OidcApi:Enabled"] = enabled.ToString(),
            ["OidcApi:UseSharedAuthGate"] = shared.ToString(),
            ["OidcApi:Issuer"] = "https://auth.example.invalid/",
            ["OidcApi:Audience"] = audience,
            ["OidcApi:ClientId"] = client,
            ["Realtime:HubPath"] = "/hubs/notifications"
        }).Build();

    private static ServiceProvider Provider(IConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(config);
        services.AddPedagoraAuthentication(config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Shared_scheme_keeps_legacy_default_and_retains_validated_token()
    {
        using var provider = Provider(Config());
        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Equal(JwtBearerDefaults.AuthenticationScheme, (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        var options = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("AuthGateOidc");
        Assert.True(options.SaveToken);
        Assert.False(options.IncludeErrorDetails);
        Assert.Equal("api://pedagora-pilot", options.TokenValidationParameters.ValidAudience);
        Assert.Contains("at+jwt", options.TokenValidationParameters.ValidTypes);
        Assert.Equal(TimeSpan.Zero, options.TokenValidationParameters.ClockSkew);
    }

    [Fact]
    public void Shared_scheme_requires_client_and_distinct_audience()
    {
        Assert.Throws<InvalidOperationException>(() => Provider(Config(client: null)));
        Assert.Throws<InvalidOperationException>(() => Provider(Config(audience: "PedagoraPilot")));
    }

    [Fact]
    public void Flag_off_keeps_previous_scheme()
    {
        using var provider = Provider(Config(shared: false, client: null));
        Assert.False(provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("AuthGateOidc").SaveToken);
    }

    [Theory]
    [InlineData("/hubs/notifications", "?access_token=abc", null, "abc", false)]
    [InlineData("/hubs/notifications/negotiate", "?access_token=abc", "Bearer abc", "abc", false)]
    [InlineData("/hubs/notifications", "?access_token=abc", "Bearer xyz", null, true)]
    [InlineData("/hubs/notifications", "?access_token=abc&access_token=xyz", null, null, true)]
    [InlineData("/api/v1/students", "?access_token=abc", null, null, false)]
    [InlineData("/hubs/notifications/other", "?access_token=abc", null, null, false)]
    public async Task Query_token_is_only_accepted_on_known_hub_routes(string path, string query, string? header, string? token, bool failed)
    {
        using var provider = Provider(Config());
        var options = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("AuthGateOidc");
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        if (header is not null) http.Request.Headers.Authorization = header;
        var context = new MessageReceivedContext(http, new AuthenticationScheme("AuthGateOidc", null, typeof(JwtBearerHandler)), options);
        await options.Events.MessageReceived(context);
        Assert.Equal(token, context.Token);
        Assert.Equal(failed, context.Result?.Failure is not null);
    }
    [Fact]
    public void Foreign_product_binding_is_rejected_at_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OidcApi:Issuer"] = "https://auth.example.invalid/",
            ["OidcApi:Audience"] = "api://mobione",
            ["OidcApi:ClientId"] = "mobione-web"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => PedagoraSharedOidc.GetSettings(config));
    }
}
