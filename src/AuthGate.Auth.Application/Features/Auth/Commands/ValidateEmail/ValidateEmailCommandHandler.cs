using AuthGate.Auth.Application.Common.Security;
using System.Security.Claims;
using AuthGate.Auth.Application.Common;
using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;
using AuthGate.Auth.Domain.Repositories;
using AuthGate.Auth.Application.Features.Auth.Commands.RegisterWithTenant;
using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace AuthGate.Auth.Application.Features.Auth.Commands.ValidateEmail;

public sealed class ValidateEmailCommandHandler : IRequestHandler<ValidateEmailCommand, Result<bool>>
{
    private readonly UserManager<User> _userManager;
    private readonly IOutboxRepository _outboxRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IApplicationProviderResolver _applicationResolver;
    private readonly ILogger<ValidateEmailCommandHandler> _logger;
    private readonly IConfiguration _configuration;

    public ValidateEmailCommandHandler(
        UserManager<User> userManager,
        IOutboxRepository outboxRepository,
        IUnitOfWork unitOfWork,
        IApplicationProviderResolver applicationResolver,
        ILogger<ValidateEmailCommandHandler> logger,
        IConfiguration configuration)
    {
        _userManager = userManager;
        _outboxRepository = outboxRepository;
        _unitOfWork = unitOfWork;
        _applicationResolver = applicationResolver;
        _logger = logger;
        _configuration = configuration;
    }

    public async Task<Result<bool>> Handle(ValidateEmailCommand request, CancellationToken cancellationToken)
    {
        var email = (request.Email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(email))
            return Result.Failure<bool>("Email is required");

        var token = request.Token ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token))
            return Result.Failure<bool>("Token is required");

        var normalizedEmail = _userManager.NormalizeEmail(email);
        if (string.IsNullOrWhiteSpace(normalizedEmail))
            return Result.Failure<bool>("Invalid token");

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await _outboxRepository.LockEmailConfirmationAsync(normalizedEmail, cancellationToken);
            var result = await ConfirmAndEnqueueAsync(email, token, cancellationToken);
            // Commit only successful confirmation and enqueue as one AuthDbContext transaction.
            if (result.IsSuccess)
                await _unitOfWork.CommitTransactionAsync(cancellationToken);
            else
                await _unitOfWork.RollbackTransactionAsync(CancellationToken.None);
            return result;
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<Result<bool>> ConfirmAndEnqueueAsync(string email, string token,
        CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByEmailAsync(email);
        if (user == null)
            return Result.Failure<bool>("Invalid token");

        if (user.DeactivatedAtUtc.HasValue || user.IsLockedOut ||
            await _userManager.IsLockedOutAsync(user) ||
            user.Status is UserStatus.Suspended or UserStatus.Deactivated)
            return Result.Failure<bool>("Invalid token");

        var firstConfirmation = !user.EmailConfirmed;
        if (firstConfirmation)
        {
            var res = await _userManager.ConfirmEmailAsync(user, token);
            if (!res.Succeeded)
            {
                _logger.LogWarning("Email confirmation failed for user {UserId}", user.Id);
                return Result.Failure<bool>("Invalid token");
            }

            _logger.LogInformation("Email confirmation succeeded for user {UserId}", user.Id);
        }
        else
        {
            if (!await _userManager.VerifyUserTokenAsync(user,
                _userManager.Options.Tokens.EmailConfirmationTokenProvider,
                "EmailConfirmation", token))
                return Result.Failure<bool>("Invalid token");

        }

        // A valid token from the standard mailbox confirmation path proves the address,
        // independently of the password or the registration auto-confirmation setting.
        var verifiedValue = ApplicationAdministratorResolver.VerifiedEmailValue(user);
        if (verifiedValue is null) return Result.Failure<bool>("Invalid token");
        var verificationClaims = await _userManager.GetClaimsAsync(user);
        if (!verificationClaims.Any(c => c.Type == ApplicationAdministratorResolver.VerifiedEmailClaim && c.Value == verifiedValue))
        {
            var saved = await _userManager.AddClaimAsync(user,
                new Claim(ApplicationAdministratorResolver.VerifiedEmailClaim, verifiedValue));
            if (!saved.Succeeded) return Result.Failure<bool>("Email verification could not be saved");
        }

        // Replaying a valid confirmation for an already active identity must not
        // reconstruct a provisioning request, even after the feature flag is disabled.
        if (!firstConfirmation && ProvisioningOperation.IsActiveIdentity(user) &&
            string.IsNullOrWhiteSpace(user.PendingClientId) &&
            string.IsNullOrWhiteSpace(user.PendingOrganizationName) &&
            string.IsNullOrWhiteSpace(user.PendingOrganizationPhone))
            return Result.Success(true);

        // Consumer applications (for example native mobile clients) can complete
        // email confirmation without creating a business organization. The client
        // configuration decides this; AuthGate does not know the product itself.
        if (!string.IsNullOrWhiteSpace(user.PendingClientId))
        {
            try
            {
                var pendingApplication = _applicationResolver.ResolveApplication(user.PendingClientId);
                if (!pendingApplication.RequiresOrganization)
                {
                    var membership = await _unitOfWork.UserAppAccess.GetAsync(
                        user.Id, pendingApplication.ClientId, cancellationToken);

                    if (membership is null || !membership.IsActive)
                        return Result.Failure<bool>("Application membership is missing or inactive");

                    user.Status = UserStatus.Active;
                    user.IsActive = true;
                    user.PendingClientId = null;
                    user.PendingOrganizationName = null;
                    user.PendingOrganizationPhone = null;
                    user.OrganizationId = null;
                    user.UpdatedAtUtc = DateTime.UtcNow;

                    var updateConsumer = await _userManager.UpdateAsync(user);
                    if (!updateConsumer.Succeeded)
                    {
                        var errors = string.Join(", ", updateConsumer.Errors.Select(e => e.Description));
                        return Result.Failure<bool>($"Email confirmed but account activation failed: {errors}");
                    }

                    await _unitOfWork.SaveChangesAsync(cancellationToken);
                    _logger.LogInformation(
                        "Email validated and organizationless application membership activated for user {UserId}, client {ClientId}",
                        user.Id, pendingApplication.ClientId);
                    return Result.Success(true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Unable to resolve pending client {ClientId} while validating email for user {UserId}",
                    user.PendingClientId, user.Id);
                return Result.Failure<bool>("Unable to resolve pending application");
            }
        }

        if (user.OrganizationId == null || user.OrganizationId == Guid.Empty)
        {
            if (string.IsNullOrWhiteSpace(user.PendingOrganizationName))
            {
                _logger.LogWarning(
                    "Email confirmed but missing PendingOrganizationName for user {UserId}",
                    user.Id);

                return Result.Failure<bool>(
                    "Email confirmé, mais les informations de création d'organisation sont manquantes. Veuillez recommencer l'inscription.");
            }

            if (user.Status == UserStatus.ProvisioningFailed)
            {
                _logger.LogInformation(
                    "Email validation acknowledged for user {UserId}, but provisioning is already in failed state. Waiting for explicit retry.",
                    user.Id);

                return Result.Success(true);
            }

            var clientId = string.IsNullOrWhiteSpace(user.PendingClientId)
                ? "locaguest-web" : user.PendingClientId;
            var history = await _outboxRepository.ListProvisioningHistoryAsync(user.Id, cancellationToken);
            var matching = new List<ProvisioningOperation>();
            foreach (var message in history)
            {
                ProvisioningOperation operation;
                try { operation = ProvisioningOperation.FromMessage(message); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
                {
                    return Result.Failure<bool>("Provisioning operation missing or ambiguous; reconciliation required");
                }
                if (!operation.Payload.AdditionalRequestId.HasValue && string.Equals(operation.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                    matching.Add(operation);
            }
            if (matching.Count > 1 || (matching.Count == 1 &&
                !string.Equals(matching[0].Payload.OrganizationName, user.PendingOrganizationName, StringComparison.Ordinal)))
                return Result.Failure<bool>("Provisioning operation missing or ambiguous; reconciliation required");
            if (matching.Count == 1)
                return Result.Success(true); // Never reconstruct even a completed or failed operation.
            if (user.Status == UserStatus.PendingProvisioning)
                return Result.Failure<bool>("Provisioning operation missing or ambiguous; reconciliation required");

            var independentActivation = firstConfirmation &&
                user.Status == UserStatus.PendingEmailConfirmation && !user.IsActive &&
                !string.IsNullOrWhiteSpace(user.PendingClientId) &&
                _configuration.GetValue<bool>("Provisioning:EnableIndependentEmailConfirmation");
            if (independentActivation)
            {
                var application = _applicationResolver.ResolveApplication(clientId);
                if (!application.RequiresOrganization || !application.AllowSelfRegistration ||
                    !string.Equals(application.ClientId, clientId, StringComparison.Ordinal))
                    return Result.Failure<bool>("auth.application_registration.incomplete");
            }

            if (user.Status != UserStatus.Active)
            {
                user.Status = UserStatus.PendingProvisioning;
                user.IsActive = false;
            }

            {
                var payload = new ProvisionOrganizationPayload
                {
                    SchemaVersion = string.IsNullOrWhiteSpace(user.PendingClientId) ? 0 : ProvisioningOperation.CurrentSchemaVersion,
                    ClientId = user.PendingClientId ?? string.Empty,
                    UserId = user.Id,
                    Email = user.Email ?? email,
                    OrganizationName = user.PendingOrganizationName,
                    Phone = user.PendingOrganizationPhone,
                    FirstName = user.FirstName ?? string.Empty,
                    LastName = user.LastName ?? string.Empty
                };

                var outbox = OutboxMessage.Create(
                    OutboxMessageType.ProvisionOrganization,
                    System.Text.Json.JsonSerializer.Serialize(payload),
                    user.Id,
                    Guid.NewGuid().ToString("N"));

                await _outboxRepository.AddAsync(outbox, cancellationToken);

                _logger.LogInformation(
                    "Provisioning outbox message {MessageId} created for user {UserId} after email validation.",
                    outbox.Id,
                    user.Id);
            }

            if (independentActivation)
            {
                // The payload is now persisted with the original context. The outer
                // transaction commits the confirmation, operation and identity together.
                user.Status = UserStatus.Active;
                user.IsActive = true;
                user.PendingClientId = null;
                user.PendingOrganizationName = null;
                user.PendingOrganizationPhone = null;
                user.UpdatedAtUtc = DateTime.UtcNow;
            }

            var updateRes = await _userManager.UpdateAsync(user);
            if (!updateRes.Succeeded)
            {
                _logger.LogWarning(
                    "Failed to update user after email confirmation for {UserId}",
                    user.Id);

                return Result.Failure<bool>("Email confirmed but provisioning could not start. Please retry.");
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation("Email validated successfully for {UserId}", user.Id);
        return Result.Success(true);
    }
}

