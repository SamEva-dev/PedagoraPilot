using AuthGate.Auth.Application.Common.Security;
using Microsoft.Extensions.Configuration;
using AuthGate.Auth.Application.Services;
using AuthGate.Auth.Application.Common.Interfaces;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Common.Clients.Models;
using AuthGate.Auth.Application.Features.Auth.Commands.RegisterWithTenant;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;
using AuthGate.Auth.Domain.Repositories;
using AuthGate.Auth.Infrastructure.Options;
using AuthGate.Auth.Infrastructure.Persistence;
using Itech.Emailing.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthGate.Auth.Infrastructure.Services;

/// <summary>
/// Background service that processes outbox messages for reliable async operations.
/// Implements the Outbox Pattern with exponential backoff retry.
/// </summary>
public class OutboxProcessorService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<OutboxProcessorService> _logger;
    private readonly OutboxProcessorOptions _options;

    public OutboxProcessorService(
        IServiceProvider serviceProvider,
        ILogger<OutboxProcessorService> logger,
        IOptions<OutboxProcessorOptions> options)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OutboxProcessorService starting...");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingMessagesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError("Error in OutboxProcessorService main loop: {ErrorType}", ex.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(_options.PollingIntervalSeconds), stoppingToken);
        }

        _logger.LogInformation("OutboxProcessorService stopping...");
    }

    private async Task ProcessPendingMessagesAsync(CancellationToken cancellationToken)
    {
        // A separate scope and transaction per message prevents a failed operation
        // from leaking tracked changes into the next message.
        for (var i = 0; i < Math.Max(1, _options.BatchSize); i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ProcessOneAsync(cancellationToken))
                break;
        }
    }

    private async Task<bool> ProcessOneAsync(CancellationToken stoppingToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IOutboxRepository>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var duration = TimeSpan.FromMinutes(Math.Clamp(_options.LockMinutes, 1, 60));
        await using var tx = await db.Database.BeginTransactionAsync(stoppingToken);
        var batch = await repository.ClaimPendingMessagesAsync(1,
            DateTime.UtcNow.Add(duration), stoppingToken);
        if (batch.Count == 0)
        {
            await tx.CommitAsync(stoppingToken);
            return false;
        }
        var message = batch[0];
        var messageId = message.Id;
        // The row lock was acquired BEFORE this savepoint: rollback to it retains ownership.
        const string workSavepoint = "outbox_work";
        await tx.CreateSavepointAsync(workSavepoint, stoppingToken);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        attempt.CancelAfter(duration);
        try
        {
            await ProcessMessageAsync(scope.ServiceProvider, message, attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            message.MarkAsProcessed();
            await uow.SaveChangesAsync(attempt.Token);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // Never save tracked business changes left over from a failed attempt.
            await tx.RollbackToSavepointAsync(workSavepoint, stoppingToken);
            db.ChangeTracker.Clear();
            message = await db.OutboxMessages.SingleAsync(x => x.Id == messageId, stoppingToken);
            // Exceptions can contain payloads or personal data. Persist a bounded type only.
            message.RecordFailure(ex.GetType().Name);
            await db.SaveChangesAsync(stoppingToken);
            _logger.LogWarning("Outbox message {MessageId} failed. ErrorType={ErrorType}, Retry={RetryCount}/{MaxRetries}",
                messageId, ex.GetType().Name, message.RetryCount, message.MaxRetries);

            // Preserve the legacy terminal status transition, but isolate it from
            // persistence of the failure counter with a second savepoint.
            if (message.IsFailed && message.Type == OutboxMessageType.ProvisionOrganization
                && message.RelatedEntityId is Guid userId && userId != Guid.Empty)
            {
                const string statusSavepoint = "outbox_failure_status";
                await tx.CreateSavepointAsync(statusSavepoint, stoppingToken);
                try
                {
                    var manager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
                    var user = await manager.FindByIdAsync(userId.ToString("D"));
                    if (user is not null && user.Status == UserStatus.PendingProvisioning &&
                        ProvisioningOperation.FromMessage(message).CanProcessFor(user) &&
                        !await manager.IsLockedOutAsync(user))
                    {
                        user.Status = UserStatus.ProvisioningFailed;
                        user.IsActive = false;
                        var result = await manager.UpdateAsync(user);
                        if (!result.Succeeded)
                            throw new InvalidOperationException("Identity status update rejected.");
                    }
                }
                catch (Exception statusEx) when (!stoppingToken.IsCancellationRequested)
                {
                    await tx.RollbackToSavepointAsync(statusSavepoint, stoppingToken);
                    db.ChangeTracker.Clear();
                    _logger.LogWarning("Outbox terminal identity status update failed for {MessageId}: {ErrorType}",
                        messageId, statusEx.GetType().Name);
                }
            }
            await tx.CommitAsync(stoppingToken);
            return true;
        }
        // Commit failure is not treated as a processing failure: its outcome may be unknown.
        await tx.CommitAsync(stoppingToken);
        _logger.LogInformation("Outbox message {MessageId} processed successfully. Type: {Type}",
            messageId, message.Type);
        return true;
    }

    private async Task ProcessMessageAsync(
        IServiceProvider serviceProvider,
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        switch (message.Type)
        {
            case OutboxMessageType.SendConfirmEmail:
                await ProcessSendConfirmEmailAsync(serviceProvider, message, cancellationToken);
                break;

            case OutboxMessageType.ProvisionOrganization:
                await ProcessProvisionOrganizationAsync(serviceProvider, message, cancellationToken);
                break;

            case OutboxMessageType.SendWelcomeEmail:
                await ProcessSendWelcomeEmailAsync(serviceProvider, message, cancellationToken);
                break;

            case OutboxMessageType.SyncPedagoraMember:
                await ProcessSyncPedagoraMemberAsync(serviceProvider, message, cancellationToken);
                break;

            default:
                _logger.LogWarning("Unknown outbox message type: {Type}", message.Type);
                break;
        }
    }

    private async Task ProcessProvisionOrganizationAsync(
    IServiceProvider serviceProvider,
    OutboxMessage message,
    CancellationToken cancellationToken)
    {
        var operation = ProvisioningOperation.FromMessage(message);
        var payload = operation.Payload;

        _logger.LogInformation(
            "Starting organization provisioning from outbox message {MessageId} for user {UserId}, retry {RetryCount}",
            message.Id,
            payload.UserId,
            message.RetryCount);

        var provisioningService = serviceProvider.GetRequiredService<IApplicationOrganizationProvisioningService>();
        var initialRoleService = serviceProvider.GetRequiredService<IApplicationInitialRoleService>();
        var userManager = serviceProvider.GetRequiredService<UserManager<User>>();

        var user = await userManager.FindByIdAsync(payload.UserId.ToString());
        if (user == null)
        {
            throw new InvalidOperationException($"User {payload.UserId} not found");
        }

        if (!user.EmailConfirmed)
        {
            throw new InvalidOperationException($"User {payload.UserId} email is not confirmed");
        }

        if (!operation.CanProcessFor(user) || await userManager.IsLockedOutAsync(user))
            throw new InvalidOperationException("Provisioning identity context is no longer eligible.");

        var orgRequest = new ApplicationOrganizationProvisioningRequest
        {
            ClientId = operation.ClientId,
            OrganizationName = payload.OrganizationName,
            OrganizationPhone = payload.Phone,
            OwnerUserId = payload.UserId,
            AdditionalProvisioningOperationId = payload.AdditionalRequestId.HasValue ? operation.OperationId : null,
            OwnerEmail = payload.Email,
            FirstName = payload.FirstName,
            LastName = payload.LastName
        };

        // Store the exact remote result in the same local transaction as the membership and completion.
        // Never guess a historical organization from a user's other memberships.
        var resultDb = serviceProvider.GetRequiredService<AuthDbContext>();
        var provisioningEntry = await resultDb.ApplicationProvisioning.AsTracking()
            .SingleOrDefaultAsync(x => x.Id == message.Id && x.UserId == operation.UserId
                && x.ClientId == operation.ClientId, cancellationToken);
        if (provisioningEntry is null)
            throw new InvalidOperationException("Provisioning operation index missing or inconsistent.");

        var applicationResolver = serviceProvider.GetRequiredService<IApplicationProviderResolver>();
        var clientApplication = applicationResolver.ResolveApplication(operation.ClientId);
        var unitOfWork = serviceProvider.GetRequiredService<IUnitOfWork>();
        var additional = payload.AdditionalRequestId.HasValue;
        var accessPolicy = ApplicationAccessPolicy.Resolve(serviceProvider.GetRequiredService<IConfiguration>(), clientApplication.ApplicationCode);
        if (additional && (!ProvisioningOperation.IsActiveIdentity(user) ||
            !AdditionalOrganizationEnrollmentPolicy.IsEnabled(applicationResolver, operation.ClientId,
                clientApplication.ApplicationCode, accessPolicy)))
            throw new InvalidOperationException("Additional organization enrollment is not enabled for this client.");
        var preflightAccess = await unitOfWork.UserAppAccess.GetAsync(user.Id, operation.ClientId, cancellationToken);
        if (additional && preflightAccess is not null && preflightAccess.ApplicationCode != clientApplication.ApplicationCode)
            throw new InvalidOperationException("Existing application access conflicts with provisioning operation.");
        if (!additional && preflightAccess is not null && (!preflightAccess.IsActive || preflightAccess.ApplicationCode != clientApplication.ApplicationCode ||
            !provisioningEntry.ResultOrganizationId.HasValue ||
            preflightAccess.OrganizationId != provisioningEntry.ResultOrganizationId))
            throw new InvalidOperationException("Existing application access conflicts with provisioning operation.");

        await initialRoleService.ValidateAvailableAsync(operation.ClientId, cancellationToken);

        var provisioned = await provisioningService.ProvisionAsync(
            orgRequest,
            idempotencyKey: operation.OperationId.ToString("D"),
            cancellationToken: cancellationToken);

        if (provisioned == null)
        {
            throw new InvalidOperationException("Application API returned null for organization provisioning");
        }

        _logger.LogInformation(
            "Organization provisioned from outbox message {MessageId}: {OrganizationId} for user {UserId}",
            message.Id,
            provisioned.OrganizationId,
            payload.UserId);

        // Acquire after the remote operation so other membership writes are not blocked by network I/O.
        await MembershipMutationLock.AcquireAsync(resultDb.Database, user.Id,
            clientApplication.ApplicationCode, cancellationToken);
        var existingAccess = await unitOfWork.UserAppAccess.GetAsync(user.Id, operation.ClientId, cancellationToken);
        if (additional && existingAccess is not null && existingAccess.ApplicationCode != clientApplication.ApplicationCode)
            throw new InvalidOperationException("Existing application access conflicts with provisioning operation.");
        if (!additional && existingAccess is not null && (!existingAccess.IsActive || existingAccess.ApplicationCode != clientApplication.ApplicationCode ||
            !provisioningEntry.ResultOrganizationId.HasValue ||
            existingAccess.OrganizationId != provisioningEntry.ResultOrganizationId))
            throw new InvalidOperationException("Existing application access conflicts with provisioning operation.");

        if (additional && provisioned.OrganizationId != operation.OperationId)
            throw new InvalidOperationException("Additional organization result mismatch.");
        provisioningEntry.RecordResult(provisioned.OrganizationId);

        // Role assignment is deliberately part of the replayable outbox operation.
        // If it fails, the message is retried and the provider receives the same
        // idempotency key, so the organization is not duplicated.
        var clientId = operation.ClientId;

        // Do not add an application-wide Identity role: the new scoped membership gets the configured initial role.
        var initialRole = additional ? initialRoleService.GetInitialRole(clientId) :
            await initialRoleService.EnsureAssignedAsync(user, clientId, cancellationToken);
        if (!additional && existingAccess == null)
        {
            await unitOfWork.UserAppAccess.AddAsync(new UserAppAccess
            {
                UserId = user.Id,
                AppId = clientId,
                ApplicationCode = clientApplication.ApplicationCode,
                OrganizationId = provisioned.OrganizationId,
                Status = "Active",
                InitialRole = initialRole,
                IsDefault = true,
                GrantedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            }, cancellationToken);
        }
        // Persist the organization-specific membership alongside the legacy application row.
        // This is idempotent when an outbox message is replayed.
        var authDb = serviceProvider.GetRequiredService<AuthDbContext>();
        await ApplicationMembershipWriter.EnsureActiveAsync(
            authDb, user.Id, clientId, clientApplication.ApplicationCode,
            provisioned.OrganizationId, initialRole, cancellationToken,
            accessPolicy);

        // UserAppAccess is the application-scoped source of truth.
        // Do not repopulate the legacy global OrganizationId here: a single AuthGate
        // account can belong to different organizations in different applications.
        if (!operation.CanProcessFor(user) || await userManager.IsLockedOutAsync(user))
            throw new InvalidOperationException("Provisioning identity context is no longer eligible.");
        // Never clear pending fields or change identity status for an already active account.
        if (operation.IsLegacyPendingIdentity(user))
        {
            user.OrganizationId = null;
            user.Status = UserStatus.Active;
            user.IsActive = true;
            user.PendingOrganizationName = null;
            user.PendingOrganizationPhone = null;
            user.PendingClientId = null;
        }

        var updateResult = additional ? IdentityResult.Success : await userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
        {
            var errors = string.Join(", ", updateResult.Errors.Select(e => e.Description));
            throw new InvalidOperationException($"Failed to update user: {errors}");
        }

        _logger.LogInformation(
            "User {UserId} provisioning completed with organization {OrganizationId} and initial role for client {ClientId} from outbox message {MessageId}",
            user.Id,
            provisioned.OrganizationId,
            clientId,
            message.Id);
    }

    private async Task ProcessSendConfirmEmailAsync(
        IServiceProvider serviceProvider,
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        var userManager = serviceProvider.GetRequiredService<UserManager<User>>();
        var configuration = serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        var emailing = serviceProvider.GetRequiredService<IEmailingService>();

        var userId = message.RelatedEntityId;
        if (userId == null || userId.Value == Guid.Empty)
        {
            throw new InvalidOperationException($"Outbox message {message.Id} has no RelatedEntityId");
        }

        var user = await userManager.FindByIdAsync(userId.Value.ToString("D"));
        if (user == null)
        {
            throw new InvalidOperationException($"User {userId} not found");
        }

        if (user.EmailConfirmed &&
            (!user.IsActive || user.Status != UserStatus.Active ||
             ApplicationAdministratorResolver.SecureResetClient(configuration, user.Email) is null ||
             await ApplicationAdministratorResolver.HasVerifiedEmailAsync(user, userManager)))
            return;

        var confirmToken = await userManager.GenerateEmailConfirmationTokenAsync(user);
        // Resolve the confirmation page for the application that initiated registration.
        // Keep the existing global URL as the fallback for LocaGuest and legacy accounts.
        // URLs are server-configured; never trust a redirect URL supplied by a browser.
        var clientId = user.PendingClientId;
        var clientSpecificUrl = !string.IsNullOrWhiteSpace(clientId)
            ? configuration[$"ClientApplications:Clients:{clientId}:ClientConfirmEmailUrls"]
            : null;
        var frontendUrl = !string.IsNullOrWhiteSpace(clientSpecificUrl)
            ? clientSpecificUrl
            : configuration["Frontend:ConfirmEmailUrl"] ?? "http://localhost:4200/confirm-email";
        var verifyUrl = $"{frontendUrl}?token={Uri.EscapeDataString(confirmToken)}&email={Uri.EscapeDataString(user.Email!)}";

        var firstName = user.FirstName ?? string.Empty;
        var subject = "Vérifiez votre adresse email";
        var htmlBody = $$"""
<h2>✉️ Vérification d'email</h2>
<p>Bonjour {{firstName}},</p>
<p>Pour finaliser votre inscription, veuillez vérifier votre adresse email en cliquant sur le bouton ci-dessous :</p>
<p><a href="{{verifyUrl}}">Vérifier mon email</a></p>
<p>Si vous n'êtes pas à l'origine de cette demande, ignorez cet email.</p>
""";

        await emailing.QueueHtmlAsync(
            toEmail: user.Email!,
            subject: subject,
            htmlContent: htmlBody,
            textContent: null,
            attachments: null,
            tags: EmailUseCaseTags.AuthConfirmEmail,
            cancellationToken: cancellationToken);
    }

    private Task ProcessSendWelcomeEmailAsync(
        IServiceProvider serviceProvider,
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        // TODO: Implement welcome email sending
        _logger.LogInformation("SendWelcomeEmail not yet implemented for message {MessageId}", message.Id);
        return Task.CompletedTask;
    }


    // Historical outbox event 5 is retained for compatibility with persisted messages.
    // The target application and URL are configuration, not product-specific code.
    private sealed record ApplicationMemberPayload(Guid UserId, Guid OrganizationId);

    private async Task ProcessSyncPedagoraMemberAsync(
        IServiceProvider serviceProvider,
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<ApplicationMemberPayload>(message.Payload)
            ?? throw new InvalidOperationException("Invalid application member outbox payload.");
        var userManager = serviceProvider.GetRequiredService<UserManager<User>>();
        var user = await userManager.FindByIdAsync(payload.UserId.ToString("D"))
            ?? throw new InvalidOperationException($"User {payload.UserId} not found.");
        await SyncApplicationMemberAsync(serviceProvider, user, payload.OrganizationId, cancellationToken);
    }

    private static async Task SyncApplicationMemberAsync(
        IServiceProvider serviceProvider,
        User user,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var appId = configuration["ApplicationMemberSync:LegacyEventAppId"];
        var endpoint = configuration["ApplicationMemberSync:MemberEndpointPath"];
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException("ApplicationMemberSync target is not configured.");
        if (!Uri.TryCreate(endpoint, UriKind.Relative, out _) || endpoint.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("ApplicationMemberSync endpoint must be a relative path.");

        var resolver = serviceProvider.GetRequiredService<IApplicationProviderResolver>();
        var jwt = serviceProvider.GetRequiredService<IJwtService>();
        var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
        var db = serviceProvider.GetRequiredService<AuthDbContext>();
        var membership = await db.UserAppAccess.AsNoTracking().SingleOrDefaultAsync(
            x => x.UserId == user.Id && x.AppId == appId && x.OrganizationId == organizationId,
            cancellationToken);
        if (membership is null)
            throw new InvalidOperationException("Application membership not found for requested organization.");

        // Only the scoped membership role is transmitted. Global Identity roles could
        // unintentionally grant permissions belonging to a different organization.
        var roles = string.IsNullOrWhiteSpace(membership.InitialRole)
            ? Array.Empty<string>()
            : new[] { membership.InitialRole };
        var active = user.IsActive && string.Equals(membership.Status, "Active", StringComparison.OrdinalIgnoreCase);
        var application = resolver.ResolveApplication(appId);
        var token = jwt.GenerateMachineToken(
            application.ProvisioningScope,
            application.MachineClientId,
            TimeSpan.FromMinutes(Math.Max(1, application.TokenLifetimeMinutes)),
            application.Audience);

        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(application.OrganizationApiBaseUrl.TrimEnd('/') + "/");
        var relativePath = endpoint.TrimStart('/').Replace("{organizationId}", organizationId.ToString("D"), StringComparison.Ordinal);
        using var request = new HttpRequestMessage(HttpMethod.Post, relativePath)
        {
            Content = JsonContent.Create(new
            {
                organizationId,
                authGateUserId = user.Id,
                email = user.Email ?? string.Empty,
                firstName = user.FirstName ?? string.Empty,
                lastName = user.LastName ?? string.Empty,
                roles,
                active
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Do not log response bodies: downstream APIs may include personal data.
            throw new HttpRequestException($"Application member sync failed. Status={(int)response.StatusCode}.");
        }
    }

}
