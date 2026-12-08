using Itech.Security.AuthGate;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Access.Assignments;

namespace PedagoraPilot.Api.Extensions;

public static class AuthenticationExtensions
{
    public static IServiceCollection AddPedagoraAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AuthGateOptions>(
            configuration.GetSection(AuthGateOptions.SectionName));

        services.AddHttpContextAccessor();

        var authGate =
            configuration.GetSection(AuthGateOptions.SectionName)
                .Get<AuthGateOptions>()
            ?? new AuthGateOptions();

        if (string.IsNullOrWhiteSpace(authGate.BaseUrl) ||
            string.IsNullOrWhiteSpace(authGate.Issuer) ||
            string.IsNullOrWhiteSpace(authGate.Audience))
        {
            throw new InvalidOperationException(
                "AuthGate BaseUrl, Issuer and Audience are required.");
        }

        services.AddHttpClient("AuthGateJwks", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        });

        // Generic internal directory transport; never reuse browser credentials or follow redirects.
        services.AddHttpClient("AuthGateAccessDirectory", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

        services.AddSingleton<AuthGateSigningKeyProvider>();

        // DI-backed named-options configuration.
        // This keeps the signing-key provider directly captured by the JwtBearer options
        // through dependency injection.
        services.AddSingleton<
            IConfigureOptions<JwtBearerOptions>,
            AuthGateJwtBearerOptionsConfigurator>();

        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme =
                    JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme =
                    JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer();

        // The shared implementation is opt-in. The legacy JWT scheme remains the default.
        if (PedagoraSharedOidc.Enabled(configuration))
        {
            var settings = PedagoraSharedOidc.GetSettings(configuration);
            if (string.Equals(settings.Audience, authGate.Audience, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("OIDC and legacy audiences must be distinct.");
            services.AddAuthentication().AddAuthGateOidc("AuthGateOidc", settings);
            // Configure AFTER AddAuthGateOidc: preserve its OnTokenValidated live session check.
            services.Configure<JwtBearerOptions>("AuthGateOidc", options =>
                options.Events.OnMessageReceived = context => PedagoraSharedOidc.ReadHubCredential(context, configuration));
        }
        // OIDC is an opt-in, identity-only scheme. Legacy JWT remains the default.
        // No organization, role, or business permission is derived from the OIDC token.
        else if (configuration.GetValue<bool>("OidcApi:Enabled"))
        {
            var issuer = configuration["OidcApi:Issuer"];
            var audience = configuration["OidcApi:Audience"];
            var settings = PedagoraSharedOidc.GetSettings(configuration);
            if (string.Equals(settings.Audience, authGate.Audience, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("OIDC and legacy audiences must be distinct.");
            if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri) ||
                issuerUri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrWhiteSpace(audience))
                throw new InvalidOperationException("OidcApi Issuer (HTTPS) and Audience are required.");

            services.AddAuthentication()
                .AddJwtBearer("AuthGateOidc", options =>
                {
                    options.Authority = issuerUri.GetLeftPart(UriPartial.Authority);
                    options.RequireHttpsMetadata = true;
                    options.MapInboundClaims = false;
                    options.IncludeErrorDetails = true;
                    options.SaveToken = false;
                    options.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context => PedagoraSharedOidc.ReadHubCredential(context, configuration),
                        OnTokenValidated = context =>
                        {
                            if (context.Principal is null || AuthGateTokenContext.Resolve(context.Principal, settings) is null)
                                context.Fail("Invalid OIDC client binding.");
                            return Task.CompletedTask;
                        }
                    };
                    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = issuerUri.AbsoluteUri,
                        ValidateAudience = true,
                        ValidAudience = audience,
                        ValidateIssuerSigningKey = true,
                        ValidateLifetime = true,
                        RequireSignedTokens = true,
                        RequireExpirationTime = true,
                        ClockSkew = TimeSpan.FromSeconds(30),
                        NameClaimType = "sub"
                    };
                });
        }

        services.AddScoped<ICurrentUser, HttpCurrentUser>();
        services.AddScoped<BusinessCohortScopeReader>();
        services.AddScoped<BusinessCohortScopeResolver>();
        services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
        services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();

        services.AddAuthorization(options =>
        {
            options.AddPolicy(
                AuthorizationPolicies.AuthGateProvisioning,
                policy =>
                {
                    policy.RequireAuthenticatedUser();

                    policy.RequireAssertion(context =>
                    {
                        var expectedScope = authGate.ProvisioningScope;

                        return context.User
                            .FindAll(AuthGateClaimNames.Scope)
                            .SelectMany(claim =>
                                claim.Value.Split(
                                    ' ',
                                    StringSplitOptions.RemoveEmptyEntries |
                                    StringSplitOptions.TrimEntries))
                            .Contains(
                                expectedScope,
                                StringComparer.OrdinalIgnoreCase);
                    });
                });
        });

        return services;
    }
}
