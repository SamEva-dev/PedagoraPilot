using Itech.Security.AuthGate;
using PedagoraPilot.Application.Branding;
using PedagoraPilot.Application.Learning.Documentary;
using Itech.Emailing.Persistence;
using Itech.Emailing.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using PedagoraPilot.Api;
using PedagoraPilot.Api.Audit;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Extensions;
using PedagoraPilot.Api.Hubs;
using PedagoraPilot.Api.Middleware;
using PedagoraPilot.Api.Readiness;
using PedagoraPilot.Application;
using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Application.Abstractions.Storage;
using PedagoraPilot.Application.Common.Realtime;
using PedagoraPilot.Infrastructure;
using PedagoraPilot.Infrastructure.Outbox;
using PedagoraPilot.Infrastructure.Persistence.Seeding;
using Serilog;
using Serilog.Events;

Log.Logger = new LoggerConfiguration().MinimumLevel.Information().MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning).Enrich.FromLogContext().WriteTo.Console().CreateBootstrapLogger();
try
{
    var builder = WebApplication.CreateBuilder(args);
    var oidcEnabled = builder.Configuration.GetValue<bool>("OidcApi:Enabled");

    Console.WriteLine(
        $"[T07] Environment = {builder.Environment.EnvironmentName}");

    Console.WriteLine(
        $"[T07] OIDC Enabled = {oidcEnabled}");

    Console.WriteLine(
        $"[T07] OIDC Issuer = {builder.Configuration["OidcApi:Issuer"]}");

    Console.WriteLine(
        $"[T07] OIDC Audience = {builder.Configuration["OidcApi:Audience"]}");
    ConfigureSerilogFilePaths(builder);
    await ObservabilitySchemaBootstrap.EnsureAsync(builder.Configuration);
    builder.Host.UseSerilog((context, services, configuration) => configuration.ReadFrom.Configuration(context.Configuration).ReadFrom.Services(services).Enrich.FromLogContext());
    builder.Services.AddScoped<BrandingService>();
    builder.Services.AddControllers();
    builder.Services.AddSingleton(builder.Configuration.GetSection("OrganizationOnboarding").Get<PedagoraPilot.Application.Organizations.Administration.OrganizationOnboardingOptions>()
        ?? new PedagoraPilot.Application.Organizations.Administration.OrganizationOnboardingOptions());
    builder.Services.AddHttpClient<PedagoraPilot.Application.Organizations.Administration.IOrganizationRegistryVerifier,
        PedagoraPilot.Api.Services.OrganizationRegistryVerifier>(client => client.Timeout = TimeSpan.FromSeconds(8))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddAuthGateRegistrationTransport();
    builder.Services.AddHttpClient("AuthGateOidcPermissions", client =>
    {
        client.Timeout = TimeSpan.FromSeconds(5);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddHttpClient("AuthGateMembershipState", client =>
    {
        client.Timeout = TimeSpan.FromSeconds(20);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHttpClient("AuthGateAccess", client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddOptions<ProductionReadinessOptions>().Bind(builder.Configuration.GetSection(ProductionReadinessOptions.SectionName)).ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<ProductionReadinessOptions>, ProductionReadinessValidator>();
    builder.Services.AddHostedService<ProductionReadinessHostedService>();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
    // Optional operational override: validated once at startup, without a frontend rebuild.
    var documentaryFile = builder.Configuration["TopicDocumentaryClassification:FilePath"];
    var documentaryCatalog = string.IsNullOrWhiteSpace(documentaryFile)
        ? TopicDocumentaryCatalog.LoadDefault()
        : TopicDocumentaryCatalog.Parse(File.ReadAllText(Path.GetFullPath(documentaryFile, builder.Environment.ContentRootPath)));
    builder.Services.AddSingleton(documentaryCatalog);
    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
    builder.Services.AddPedagoraAuthentication(builder.Configuration);
    builder.Services.AddScoped<OwnershipTransferLocalTransaction>();
    builder.Services.AddSingleton<IOwnershipTransferRecoverySteps, ScopedOwnershipTransferRecoverySteps>();
    builder.Services.AddSingleton<OwnershipTransferRecoveryCoordinator>();
    builder.Services.AddHostedService<OwnershipTransferRecoveryWorker>();
    builder.Services.AddScoped<IAuditWriter, HttpAuditWriter>();
    builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection(IdempotencyOptions.SectionName));
    builder.Services.AddSingleton<WorkspaceRealtimeConnections>();
    builder.Services.AddSingleton<WorkspaceRealtimeHubFilter>();
    builder.Services.AddSignalR(options =>
    {
        options.EnableDetailedErrors = builder.Environment.IsDevelopment();
        options.MaximumReceiveMessageSize = 64 * 1024;
    }).AddHubOptions<NotificationsHub>(options => options.AddFilter<WorkspaceRealtimeHubFilter>());
    if (PedagoraSharedOidc.Enabled(builder.Configuration))
        builder.Services.AddAuthGateLiveHubs();
    builder.Services.AddScoped<IRealtimeOutboxTransport, SignalROutboxTransport>();
    builder.Services.AddScoped<DomainRelay.Abstractions.INotificationHandler<RealtimeDomainEventNotification>, SignalRRealtimeNotificationHandler>();
    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("Frontend", policy =>
        {
            if (allowedOrigins.Length == 0)
                return;
            policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
        });
    });
    var app = builder.Build();
    if (app.Environment.IsDevelopment())
    {
        var provider = app.Services.GetRequiredService<
            Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();

        var schemes = await provider.GetAllSchemesAsync();

        foreach (var scheme in schemes)
        {
            app.Logger.LogInformation(
                "[T07] Authentication scheme: {Scheme}",
                scheme.Name);
        }
    }

    if (app.Environment.IsProduction() &&
        (!Enum.TryParse<QuestPDF.Infrastructure.LicenseType>(app.Configuration["Signatures:Pdf:QuestPdfLicense"], true, out var pdfLicense) || !Enum.IsDefined(pdfLicense)))
        throw new InvalidOperationException("Signatures:Pdf:QuestPdfLicense must be configured before Production migrations.");
    // Verify actual storage/scanner implementations before any database migration.
    // Provider names in configuration alone do not prove production readiness.
    ProductionDependencyGuard.Validate(
        app.Environment,
        app.Services.GetRequiredService<IOptions<ProductionReadinessOptions>>().Value,
        app.Services.GetRequiredService<IObjectStorage>().GetType(),
        app.Services.GetRequiredService<IFileSecurityScanner>().GetType());
    await ProductionExternalDependencies.VerifyAsync(app.Services, app.Environment);

    MigrationManager.ApplyMigrations(app);
    await CatalogReferenceDataSeeder.SeedAsync(app.Services);

    app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
    app.UseMiddleware<CorrelationIdMiddleware>();
    app.UseMiddleware<SecurityHeadersMiddleware>();
    app.UseSerilogRequestLogging();
    app.UseMiddleware<ExceptionHandlingMiddleware>();
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    app.UseHttpsRedirection();
    app.UseCors("Frontend");
    app.UseAuthentication();
    app.UseMiddleware<OidcBusinessContextMiddleware>();
    // Revocations must take effect even when an already-issued JWT is still valid.
    app.UseMiddleware<ActiveWorkspaceAuthorizationMiddleware>();
    app.UseMiddleware<TenantIdentityMiddleware>();
    app.UseAuthorization();
    app.UseMiddleware<OrganizationOnboardingMiddleware>();
    app.UseMiddleware<IdempotencyMiddleware>();
    app.MapControllers();
    app.MapHub<NotificationsHub>(builder.Configuration["Realtime:HubPath"] ?? "/hubs/notifications",
        options => options.CloseOnAuthenticationExpiration = true);
    app.MapBrevoTransactionalWebhook("/api/webhooks/brevo/transactional");
    await ApplyEmailingMigrationsAsync(app);
    await VerifyEmailingS20SchemaAsync(app);
    await WarmAuthGateSigningKeysAsync(app);
    Log.Information("Pedagora Pilot API starting. Environment={Environment}", app.Environment.EnvironmentName);
    await app.RunAsync();
}
catch (Exception exception)
{
    Log.Fatal(exception, "Pedagora Pilot API terminated unexpectedly.");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}


static async Task ApplyEmailingMigrationsAsync(WebApplication app)
{
    if (!app.Configuration.GetValue("Emailing:ApplyMigrationsOnStartup", false))
        return;

    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<EmailingDbContext>();

    try
    {
        await db.Database.MigrateAsync();
        Log.Information("Itech.Emailing database migrations applied successfully.");
    }
    catch (Exception exception)
    {
        Log.Fatal(exception, "Unable to apply Itech.Emailing database migrations.");
        throw;
    }
}

static async Task WarmAuthGateSigningKeysAsync(WebApplication app)
{
    try
    {
        var provider = app.Services.GetRequiredService<PedagoraPilot.Api.Authorization.AuthGateSigningKeyProvider>();
        await provider.RefreshAsync();
    }
    catch (Exception exception)
    {
        Log.Warning(exception, "AuthGate JWKS warm-up failed. The first authenticated request will retry.");
    }
}

static void ConfigureSerilogFilePaths(WebApplicationBuilder builder)
{
    const string envVar = "PEDAGORA_PILOT_HOME";
    var home = Environment.GetEnvironmentVariable(envVar);
    if (string.IsNullOrWhiteSpace(home))
    {
        var baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDirectory))
            baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(baseDirectory))
            baseDirectory = AppContext.BaseDirectory;
        home = Path.Combine(baseDirectory, "PedagoraPilot");
        Environment.SetEnvironmentVariable(envVar, home, EnvironmentVariableTarget.Process);
    }

    var applicationLog = Path.Combine(home, "log", "PedagoraPilot", "PedagoraPilotService_log.txt");
    var efLog = Path.Combine(home, "log", "PedagoraPilot", "EntityFramework", "EntityFramework_log.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(applicationLog)!);
    Directory.CreateDirectory(Path.GetDirectoryName(efLog)!);
    // Keep the indexes synchronized with appsettings*.json WriteTo sections.
    builder.Configuration["Serilog:WriteTo:1:Args:configureLogger:WriteTo:0:Args:path"] = applicationLog;
    builder.Configuration["Serilog:WriteTo:2:Args:configureLogger:WriteTo:0:Args:path"] = efLog;
}

// Fail fast instead of starting a production worker against an old schema.
static async Task VerifyEmailingS20SchemaAsync(WebApplication app)
{
    if (!app.Environment.IsProduction()) return;
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<EmailingDbContext>();
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter) await connection.OpenAsync();
    try
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT "IdempotencyKey", "PayloadSha256", "DispatchLeaseId"
            FROM emailing."EmailMessages" LIMIT 0
            """;
        await command.ExecuteNonQueryAsync();
        command.CommandText = """
            SELECT COUNT(*) FROM pg_indexes
            WHERE schemaname = 'emailing'
              AND tablename = 'EmailMessages'
              AND indexname = 'IX_EmailMessages_IdempotencyKey'
              AND indexdef ILIKE '%UNIQUE%'
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("The unique email idempotency index is missing.");
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            "Itech.Emailing S20 schema is missing. Apply email migrations before Production startup.", ex);
    }
    finally { if (closeAfter) await connection.CloseAsync(); }
}

public partial class Program;
