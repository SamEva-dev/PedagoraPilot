using OpenIddict.Abstractions;
using AuthGate.Auth;
using AuthGate.Auth.Infrastructure;
using AuthGate.Auth.Infrastructure.Services;
using AuthGate.Auth.Application;
using AuthGate.Auth.Extensions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using System.Text;
using AuthGate.Auth.Infrastructure.Jobs;
using AuthGate.Auth.Infrastructure.Options;
using AuthGate.Auth.Middleware;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuthGate.Auth.Oidc;
using AuthGate.Auth.Security;
using AuthGate.Auth.Application.Common.Interfaces;

namespace AuthGate.Auth;

public class Startup
{
    public Startup(IConfiguration configuration, IWebHostEnvironment env)
    {
        Configuration = configuration;
        Env = env;
    }

    public IConfiguration Configuration { get; }
    public IWebHostEnvironment Env { get; }

    public void ConfigureServices(IServiceCollection services)
    {
        AuthGate.Auth.Controllers.InternalApplicationCallerPolicy.ValidateConfiguration(Configuration);
        AuthGate.Auth.Application.Common.Clients.ClientAuthorizationConfiguration.Validate(Configuration);
        AuthGate.Auth.Controllers.InternalMembershipPolicy.ValidateExplicitPolicies(Configuration);
        _ = AuthGate.Auth.Controllers.PedagoraAccessPolicyCompatibility.Resolve(Configuration);

        // Validate the registration expiration before any background cleanup can run.
        _ = AuthGate.Auth.Application.Common.Security.UnconfirmedAccountLifetime.GetTtlMinutes(Configuration);

        // Add Application and Infrastructure layers
        services.AddApplication();
        services.AddInfrastructure(Configuration);

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName: "AuthGate.Auth"))
            .WithTracing(tracing =>
            {
                tracing
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddEntityFrameworkCoreInstrumentation();

                var otlpEndpoint = Configuration["OpenTelemetry:Otlp:Endpoint"];
                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    tracing.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();

                metrics.AddPrometheusExporter();
            });

        services.AddIdentityService(Configuration, Env);
        services.AddAuthGateOidc(Configuration, Env);
        services.AddScoped<AuthGate.Auth.Application.Services.IMfaSessionRevoker, MfaOidcSessionRevoker>();
        services.AddScoped<AuthGate.Auth.Application.Services.IApplicationSessionRevoker, ApplicationOidcSessionRevoker>();
        if (Configuration.GetValue<bool>("Oidc:Enabled"))
            services.AddHostedService<ConfiguredAdministratorReconciliationService>();

        // HttpContextAccessor
        services.AddHttpContextAccessor();

        // Permission-based Authorization
        services.AddPermissionAuthorization();
        services.AddScoped<IAdministrativeManagerGrantReader, AdministrativeManagerGrantReader>();
        services.AddScoped<AdministrativeLegacySessionValidator>();

        // Rate Limiting
        services.AddRateLimitingPolicies();

        // OIDC browser login/logout HTML forms use [ValidateAntiForgeryToken].
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "__Host-AuthGate.Antiforgery";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.Path = "/";
        });

        // Controllers
        services.AddControllersWithViews()
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            });

        services.Configure<AuditRetentionOptions>(Configuration.GetSection("AuditRetention"));
        services.AddHostedService<AuditRetentionHostedService>();

        services.Configure<UnconfirmedAccountCleanupOptions>(Configuration.GetSection("UnconfirmedAccountCleanup"));
        services.AddHostedService<UnconfirmedAccountCleanupHostedService>();

        // Outbox Processor for reliable async operations (Registration, etc.)
        services.Configure<OutboxProcessorOptions>(Configuration.GetSection(OutboxProcessorOptions.SectionName));
        services.AddHostedService<OutboxProcessorService>();

        // Health Checks
        services.AddHealthChecks()
            .AddDbContextCheck<AuthGate.Auth.Infrastructure.Persistence.AuthDbContext>("database", tags: new[] { "ready" })
            .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy(), tags: new[] { "live" });

        // CORS
        services.AddCors(options =>
        {
            options.AddPolicy("AllowFrontend", policy =>
            {
                var allowedOrigins = Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ??
                new[] { "http://localhost:4200", "http://localhost:4300", 
                    "http://localhost:4400", "http://localhost:4600" };
                policy.WithOrigins(allowedOrigins)
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();
            });
        });

        // JWT Authentication with RSA
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            var aspnetEnv = Configuration["ASPNETCORE_ENVIRONMENT"];
            var isDev = string.Equals(aspnetEnv, Environments.Development, StringComparison.OrdinalIgnoreCase);
            options.RequireHttpsMetadata = !isDev;
            options.SaveToken = true;
            if (Configuration.GetValue<bool>("Oidc:Enabled"))
                options.ForwardDefaultSelector = context =>
                {
                    var path = context.Request.Path;
                    if (!(path.StartsWithSegments("/api/admin/users") || path.StartsWithSegments("/api/admin/sessions") ||
                          path.StartsWithSegments("/api/users") || path.StartsWithSegments("/api/roles") ||
                          path.StartsWithSegments("/api/permissions") || path.StartsWithSegments("/api/auditlogs"))) return null;
                    var header = context.Request.Headers.Authorization.ToString();
                    if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
                    // Selection only; the dedicated scheme performs all cryptographic validation.
                    try
                    {
                        var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(header[7..]);
                        return token.Audiences.Any(a => PlatformOidcValidation.Resources(Configuration).Contains(a, StringComparer.Ordinal))
                            ? PlatformOidcValidation.Scheme : null;
                    }
                    catch (ArgumentException) { return null; }
                };

            // Configure token validation with RSA key resolver
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    // Get RSA key service and configure validation parameters
                    var rsaKeyService = context.HttpContext.RequestServices.GetRequiredService<RsaKeyService>();
                    context.Options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKeyResolver = (_, _, kid, _) =>
                        {
                            // Allow validation against all non-pruned public keys to support key rotation
                            var keys = rsaKeyService.GetAllPublicParameters();
                            if (!string.IsNullOrWhiteSpace(kid))
                            {
                                keys = keys.Where(k => string.Equals(k.Kid, kid, StringComparison.Ordinal)).ToList();
                            }

                            return keys
                                .Select(k => (SecurityKey)new RsaSecurityKey(k.PublicParameters) { KeyId = k.Kid })
                                .ToList();
                        },
                        ValidateIssuer = true,
                        ValidIssuer = Configuration["Jwt:Issuer"],
                        ValidateAudience = true,
                        ValidAudiences = new[]
                        {
                            Configuration["Jwt:Audience"]
                        }
                        .Concat(
                            Configuration
                                .GetSection("ClientApplications:Clients")
                                .GetChildren()
                                .Select(section => section["Audience"]))
                        .Where(audience => !string.IsNullOrWhiteSpace(audience))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray()!,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero
                    };
                    return Task.CompletedTask;
                },
                OnTokenValidated = AdministrativeLegacyDownstream.ValidateAsync
            };
        });

        // S10: dedicated bearer scheme used ONLY by the effective-permissions endpoint.
        // Tokens are issued by AuthGate but are addressed to the product APIs, not to
        // AuthGate's historical JWT audience. Never broaden the default Bearer scheme.
        if (Configuration.GetValue<bool>("Oidc:Enabled"))
        {
            var oidcIssuer = Configuration["Oidc:Issuer"]
                ?? throw new InvalidOperationException("Oidc:Issuer missing.");
            var resources = OidcApplicationRegistry.ProductResources(Configuration);
            if (resources.Length == 0)
                throw new InvalidOperationException("S10: no enabled OIDC product resources configured.");
            services.AddAuthentication().AddJwtBearer(PlatformOidcValidation.Scheme, options =>
            {
                options.Authority = oidcIssuer.TrimEnd('/');
                options.RequireHttpsMetadata = !Env.IsDevelopment();
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = oidcIssuer, ValidAudiences = PlatformOidcValidation.Resources(Configuration),
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
                    RequireExpirationTime = true, RequireSignedTokens = true, ValidateIssuerSigningKey = true,
                    ValidTypes = ["at+jwt"], ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ClockSkew = TimeSpan.Zero, NameClaimType = "sub", RoleClaimType = "role"
                };
                options.Events = new JwtBearerEvents { OnTokenValidated = PlatformOidcValidation.ValidateAsync };
            });
            services.AddAuthentication().AddJwtBearer("OidcPermissionResolution", options =>
            {
                options.Authority = oidcIssuer.TrimEnd('/');
                options.RequireHttpsMetadata = !Env.IsDevelopment();
                options.MapInboundClaims = false;
                options.SaveToken = false;
                // Always enforce client binding; database validation retains its existing feature flag.
                options.Events = new JwtBearerEvents
                {
                    OnAuthenticationFailed = context =>
                    {
                        // Online validation failures are classified by the middleware, not as invalid JWTs.
                        if (context.Exception is OidcOnlineValidationException) return Task.CompletedTask;
                        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Startup>>();
                        logger.LogWarning("OIDC_JWT_VALIDATION_FAILED Scheme={Scheme} ExceptionType={ExceptionType} TraceId={TraceId}",
                            context.Scheme.Name, context.Exception.GetType().Name, context.HttpContext.TraceIdentifier);
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = async context =>
                    {
                        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Startup>>();
                        void Reject(string reason)
                        {
                            logger.LogWarning("OIDC_SESSION_VALIDATION_FAILED Reason={Reason} TraceId={TraceId}",
                                reason, context.HttpContext.TraceIdentifier);
                            context.Fail(reason);
                        }
                        var principal = context.Principal;
                        var binding = principal is null ? null : OidcTokenBinding.Resolve(principal);
                        var client = binding is null ? null : OidcApplicationRegistry.Resolve(Configuration, principal!);
                        if (binding is null || client is null || !ConfiguredAdministratorTokenPolicy.HasValidContext(principal!, client))
                        {
                            Reject("OIDC_CLIENT_BINDING_INVALID");
                            return;
                        }
                        if (!Configuration.GetValue<bool>("Oidc:EnforceTokenEntryValidation"))
                        {
                            Reject("OIDC_ONLINE_VALIDATION_REQUIRED");
                            return;
                        }
                        var tokenIds = principal!.FindAll(OpenIddictConstants.Claims.Private.TokenId).ToArray();
                        if (tokenIds.Length != 1 || string.IsNullOrWhiteSpace(tokenIds[0].Value))
                        {
                            Reject("OIDC_TOKEN_ENTRY_ID_MISSING");
                            return;
                        }
                        await OidcOnlineValidation.ExecuteAsync(context.HttpContext, async () =>
                        {
                            if (!await OidcTokenEntryBinding.IsValidAsync(context.HttpContext.RequestServices,
                                binding, tokenIds[0].Value, context.HttpContext.RequestAborted))
                            {
                                Reject("OIDC_TOKEN_REVOKED_OR_INVALID");
                                return;
                            }
                            if (!await ConfiguredAdministratorTokenPolicy.IsCurrentAsync(context.HttpContext.RequestServices,
                                Configuration, principal!, client, binding.Subject, context.HttpContext.RequestAborted))
                                Reject("OIDC_ADMIN_GRANT_REVOKED_OR_INVALID");
                        });
                    }
                };
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = oidcIssuer,
                    ValidateAudience = true,
                    ValidAudiences = resources!,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidTypes = ["at+jwt"], ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = "sub"
                };
            });
        }

        services.AddAuthorization();

        // Swagger
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "AuthGate API",
                Version = "v1",
                Description = "Authentication and Authorization API with JWT, MFA, RBAC/PBAC",
                Contact = new OpenApiContact
                {
                    Name = "AuthGate",
                    Email = "support@authgate.com"
                }
            });

            // Add JWT authentication to Swagger
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token in the text input below.",
                Name = "Authorization",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.ApiKey,
                Scheme = "Bearer"
            });

            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference
                        {
                            Type = ReferenceType.SecurityScheme,
                            Id = "Bearer"
                        }
                    },
                    Array.Empty<string>()
                }
            });
        });
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        EnsureAuthGateLogDirectories();
        // System catalogs may be seeded explicitly in any environment. Never create
        // built-in accounts with known passwords as a side effect of starting AuthGate.
        // Application-specific demo identities are strictly development-only.
        using (var scope = app.ApplicationServices.CreateScope())
        {
            var seeder = scope.ServiceProvider
                .GetRequiredService<AuthGate.Auth.Infrastructure.Persistence.DataSeeding.AuthDbSeeder>();

            if (Configuration.GetValue<bool>("Identity:SeedRoles", true))
                seeder.EnsureRolesAndPermissionsAsync().GetAwaiter().GetResult();

            // Administrative identities are never created or promoted at startup.
            // ApplicationAdministrators is evaluated at authentication/authorization time.

            if (env.IsDevelopment())
            {
                if (Configuration.GetValue<bool>("Demo:PedagoraPilot:Enabled"))
                    seeder.EnsurePedagoraDemoUsersAsync(Configuration).GetAwaiter().GetResult();
            }

            // OIDC client registration requires the reviewed OpenIddict migration.
            // OIDC stays disabled in every existing environment until it is ready.
            if (Configuration.GetValue<bool>("Oidc:Enabled"))
                scope.ServiceProvider.SeedAuthGateOidcClientsAsync(Configuration).GetAwaiter().GetResult();
        }

        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/error");
        }

        var swaggerEnabled = env.IsDevelopment() || Configuration.GetValue<bool>("Swagger:Enabled");
        if (env.IsDevelopment() || env.IsStaging())
        {
            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "AuthGate API v1");
                c.RoutePrefix = "swagger";
            });
        }

        var forceHttpsConfigured = Configuration.GetValue<bool?>("Security:ForceHttps");
        var forceHttps = forceHttpsConfigured ?? env.IsProduction();
        if (forceHttps)
        {
            app.UseHsts();
            if (env.IsDevelopment())
            {
                app.UseHttpsRedirection();
            }
        }

        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
                context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
                context.Response.Headers.TryAdd("Content-Security-Policy", "frame-ancestors 'none';");
                return Task.CompletedTask;
            });

            await next();
        });

        app.UseMiddleware<CorrelationIdMiddleware>();

        app.UseSerilogRequestLogging();

        app.UseObservabilityEnrichment();

        // Classify abandoned permission reads before Serilog completes the request.
        app.UseMiddleware<PermissionReadCancellationMiddleware>();

        app.UseRouting();

        app.UseCors("AllowFrontend");

        // Rate Limiting must be after UseRouting and before UseAuthentication
        app.UseRateLimiter();

        app.UseAuthentication();
        app.UseAuthorization();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();

            endpoints.MapPrometheusScrapingEndpoint("/metrics").RequireAuthorization();

            endpoints.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = _ => true,
                ResponseWriter = async (context, report) =>
                {
                    context.Response.ContentType = "application/json";
                    var result = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        status = report.Status.ToString(),
                        timestamp = DateTime.UtcNow,
                        service = "AuthGate",
                        checks = report.Entries.Select(e => new
                        {
                            name = e.Key,
                            status = e.Value.Status.ToString(),
                            description = e.Value.Description,
                            duration = e.Value.Duration.TotalMilliseconds
                        })
                    });
                    await context.Response.WriteAsync(result);
                }
            }).AllowAnonymous();

            // Public SaaS health endpoint (Uptime-Kuma)
            endpoints.MapHealthChecks("/healthz", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = _ => true
            }).AllowAnonymous();

            // Readiness probe
            endpoints.MapHealthChecks("/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready")
            }).AllowAnonymous();

            endpoints.MapHealthChecks("/healthz/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready")
            }).AllowAnonymous();

            // Liveness probe
            endpoints.MapHealthChecks("/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("live")
            }).AllowAnonymous();

            endpoints.MapHealthChecks("/healthz/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("live")
            }).AllowAnonymous();
        });
    }

    private void EnsureAuthGateLogDirectories()
    {
        // 1) Récupère la variable
        var home = Environment.GetEnvironmentVariable("AUTHGATE_HOME");

        // 2) Si elle n’existe pas au runtime, on la force (au niveau Process)
        //    Important : mets bien un trailing backslash : E:\ (pas E:)
        if (string.IsNullOrWhiteSpace(home))
        {
            home = @"E:\";
            Environment.SetEnvironmentVariable("AUTHGATE_HOME", home, EnvironmentVariableTarget.Process);
        }

        // 3) Crée les dossiers attendus par tes sinks fichier
        var authGateDir = Path.Combine(home, "log", "AuthGate");
        var efDir = Path.Combine(authGateDir, "EntityFramework");

        Directory.CreateDirectory(authGateDir);
        Directory.CreateDirectory(efDir);
    }
}

