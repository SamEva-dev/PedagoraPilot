using PedagoraPilot.Api.Extensions;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace PedagoraPilot.Api.Authorization;

/// <summary>
/// Configures the Pedagora JWT bearer scheme with a DI-backed AuthGate signing-key provider.
/// The AllowHttpForDevelopment setting is read directly from IConfiguration because
/// AuthGateOptions does not expose that property.
/// </summary>
public sealed class AuthGateJwtBearerOptionsConfigurator(
    AuthGateSigningKeyProvider signingKeys,
    IOptions<AuthGateOptions> authGateOptions,
    IConfiguration configuration,
    ILogger<AuthGateJwtBearerOptionsConfigurator> logger)
    : IConfigureNamedOptions<JwtBearerOptions>
{
    private readonly AuthGateOptions _authGate = authGateOptions.Value;

    // An ambiguous or foreign audience must not be routed as an OIDC credential.
    // This predicate does not validate tokens or produce an authenticated principal.
    public static bool IsExclusiveOidcAudience(JwtSecurityToken token, string? oidcAudience, string? legacyAudience)
    {
        if (string.IsNullOrWhiteSpace(oidcAudience) ||
            string.Equals(oidcAudience, legacyAudience, StringComparison.OrdinalIgnoreCase))
            return false;
        var audiences = token.Audiences.ToArray();
        return audiences.Length == 1 && string.Equals(audiences[0], oidcAudience, StringComparison.Ordinal);
    }

    public void Configure(JwtBearerOptions options) =>
        Configure(JwtBearerDefaults.AuthenticationScheme, options);

    public void Configure(string? name, JwtBearerOptions options)
    {
        if (!string.Equals(name, JwtBearerDefaults.AuthenticationScheme, StringComparison.Ordinal))
            return;

        options.RequireHttpsMetadata =
            !configuration.GetValue("AuthGate:AllowHttpForDevelopment", false);

        options.SaveToken = false;
        options.IncludeErrorDetails = true;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeyResolver = (_, _, kid, _) => signingKeys.Resolve(kid),

            ValidateIssuer = true,
            ValidIssuer = _authGate.Issuer,

            ValidateAudience = true,
            ValidAudience = _authGate.Audience,

            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(30),

            NameClaimType = "email",
            RoleClaimType = ClaimTypes.Role,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = async context =>
            {
                // These endpoints explicitly require the separate AuthGateOidc scheme.
                // The legacy Bearer handler is the default middleware scheme and must
                // not try to validate an OIDC token against the legacy audience.
                // NoResult() skips THIS handler only; the endpoint still validates the
                // same token with AuthGateOidc (issuer, audience, signature, lifetime).
                if (configuration.GetValue<bool>("OidcApi:Enabled"))
                {
                    var path = context.Request.Path;
                    if (path.StartsWithSegments("/api/v1/oidc", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(path.Value, "/api/v1/session/bootstrap", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(path.Value, "/api/v1/session/context", StringComparison.OrdinalIgnoreCase))
                    {
                        context.NoResult();
                        return;
                    }
                }

                await PedagoraSharedOidc.ReadHubCredential(context, configuration);
                if (context.Result is not null) return;

                var rawToken = context.Token;

                if (string.IsNullOrWhiteSpace(rawToken))
                {
                    var authorization = context.Request.Headers.Authorization.ToString();
                    if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        rawToken = authorization["Bearer ".Length..].Trim();
                }

                if (string.IsNullOrWhiteSpace(rawToken))
                    return;

                string? kid = null;
                try
                {
                    var token = new JwtSecurityTokenHandler().ReadJwtToken(rawToken);
                    // Routing hint ONLY: never trust unvalidated claims for authentication.
                    // Keep the default Legacy scheme anonymous for OIDC credentials so the
                    // dedicated OIDC business middleware performs full validation and builds
                    // the server-authorized workspace principal. Do not forward the default
                    // scheme to OIDC: that would bypass the middleware's anonymous guard.
                    if (configuration.GetValue<bool>("OidcApi:Enabled") &&
                        IsExclusiveOidcAudience(token, configuration["OidcApi:Audience"], _authGate.Audience))
                    {
                        context.NoResult();
                        return;
                    }
                    kid = token.Header.Kid;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Unable to read JWT header before AuthGate key resolution. Path={Path}",
                        context.Request.Path);
                }

                if (!signingKeys.HasKeys ||
                    (!string.IsNullOrWhiteSpace(kid) && !signingKeys.ContainsKey(kid)))
                {
                    await signingKeys.RefreshAsync(context.HttpContext.RequestAborted)
                        .ConfigureAwait(false);
                }
            },

            OnAuthenticationFailed = async context =>
            {
                logger.LogError(
                    context.Exception,
                    "JWT authentication failed. Path={Path} ExceptionType={ExceptionType} Message={Message}",
                    context.Request.Path,
                    context.Exception.GetType().FullName,
                    context.Exception.Message);

                if (context.Exception is SecurityTokenSignatureKeyNotFoundException)
                {
                    try
                    {
                        await signingKeys.RefreshAsync(context.HttpContext.RequestAborted)
                            .ConfigureAwait(false);
                    }
                    catch (Exception refreshException)
                    {
                        logger.LogWarning(
                            refreshException,
                            "Unable to refresh AuthGate JWKS after signature key miss.");
                    }
                }
            },

            OnChallenge = context =>
            {
                logger.LogWarning(
                    "JWT challenge. Path={Path} Error={Error} Description={Description}",
                    context.Request.Path,
                    context.Error,
                    context.ErrorDescription);

                return Task.CompletedTask;
            },

            OnTokenValidated = context =>
            {
                var principal = context.Principal;

                logger.LogDebug(
                    "JWT validated. Path={Path} Subject={Subject} Scope={Scope}",
                    context.Request.Path,
                    principal?.FindFirst("sub")?.Value,
                    principal?.FindFirst("scope")?.Value);

                return Task.CompletedTask;
            }
        };
    }
}
