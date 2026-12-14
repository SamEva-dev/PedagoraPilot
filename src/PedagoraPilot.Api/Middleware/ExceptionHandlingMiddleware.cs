using DomainRelay.Exceptions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Common;
using PedagoraPilot.Domain.Common;

namespace PedagoraPilot.Api.Middleware;
public sealed class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;
    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        // DomainRelay can wrap handler and pipeline exceptions. Translate only known
        // application errors, never the wrapper message or arbitrary nested exceptions.
        catch (DomainRelayException exception)
        {
            var underlying = UnwrapDomainRelay(exception);
            switch (underlying)
            {
                case OperationCanceledException when context.RequestAborted.IsCancellationRequested:
                    _logger.LogDebug("Client disconnected; canceled DomainRelay request. TraceId={TraceId}", context.TraceIdentifier);
                    break;
                case ApplicationExceptionBase application:
                    _logger.LogWarning("Request rejected by application rule {ErrorKey}. TraceId={TraceId}",
                        application.ErrorKey, context.TraceIdentifier);
                    await WriteAsync(context, application.StatusCode, application.ErrorKey, application.Parameters);
                    break;
                case ValidationException validation:
                    var errors = validation.Errors.GroupBy(failure => failure.PropertyName)
                        .ToDictionary(group => group.Key,
                            group => group.Select(failure => string.IsNullOrWhiteSpace(failure.ErrorCode)
                                ? ErrorKeys.ValidationFailed : failure.ErrorCode)
                                .Distinct(StringComparer.Ordinal).ToArray());
                    await WriteAsync(context, StatusCodes.Status400BadRequest, ErrorKeys.ValidationFailed, errors: errors);
                    break;
                case DomainException domain:
                    await WriteAsync(context, StatusCodes.Status400BadRequest, domain.ErrorKey);
                    break;
                case DbUpdateException database when IsTrainingSiteUniqueConflict(database):
                    _logger.LogWarning("Training site code or external key already exists. TraceId={TraceId}", context.TraceIdentifier);
                    await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.SiteCodeAlreadyExists);
                    break;
                case DbUpdateException database when IsCertificationSchemeUniqueConflict(database):
                    await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.CertificationSchemeAlreadyExists);
                    break;
                case DbUpdateException database when IsDeaStructureUniqueConflict(database):
                    _logger.LogWarning("Concurrent DEA structure initialization. TraceId={TraceId}", context.TraceIdentifier);
                    await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.DeaStructureChanged);
                    break;
                case DbUpdateException database when TryResolveEnrollmentJuryConflict(database, out var uniqueError):
                    _logger.LogWarning("Concurrent jury assignment or enrollment rejected. TraceId={TraceId}", context.TraceIdentifier);
                    await WriteAsync(context, StatusCodes.Status409Conflict, uniqueError);
                    break;
                case Exception database when IsSerializableConflict(database):
                    _logger.LogWarning("Concurrent transaction rejected. TraceId={TraceId}", context.TraceIdentifier);
                    await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.ConcurrencyConflict);
                    break;
                case DbUpdateConcurrencyException:
                    _logger.LogWarning(exception, "Wrapped optimistic concurrency conflict.");
                    await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.ConcurrencyConflict);
                    break;
                default:
                    _logger.LogError(exception, "Unhandled DomainRelay request exception. TraceId={TraceId}", context.TraceIdentifier);
                    await WriteAsync(context, StatusCodes.Status500InternalServerError, ErrorKeys.Unexpected);
                    break;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug("Client disconnected; canceled request. TraceId={TraceId}", context.TraceIdentifier);
        }
        // Kestrel can reject an incomplete or oversized request while the
        // idempotency middleware is still reading the body. This is a client
        // request error, not an unexpected application failure.
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException exception)
            when (exception.StatusCode is StatusCodes.Status400BadRequest or StatusCodes.Status413PayloadTooLarge)
        {
            _logger.LogDebug("Invalid HTTP request body. Status={StatusCode}. TraceId={TraceId}",
                exception.StatusCode, context.TraceIdentifier);
            if (context.RequestAborted.IsCancellationRequested)
                return;
            if (context.Response.HasStarted)
                throw;
            await WriteAsync(context, exception.StatusCode, ErrorKeys.ValidationFailed);
        }
        catch (ValidationException exception)
        {
            var errors = exception.Errors.GroupBy(failure => failure.PropertyName).ToDictionary(group => group.Key, group => group.Select(failure => string.IsNullOrWhiteSpace(failure.ErrorCode) ? ErrorKeys.ValidationFailed : failure.ErrorCode).Distinct(StringComparer.Ordinal).ToArray());
            await WriteAsync(context, StatusCodes.Status400BadRequest, ErrorKeys.ValidationFailed, errors: errors);
        }
        catch (ApplicationExceptionBase exception)
        {
            await WriteAsync(context, exception.StatusCode, exception.ErrorKey, exception.Parameters);
        }
        catch (DomainException exception)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, exception.ErrorKey);
        }
        catch (Exception exception) when (IsSerializableConflict(exception))
        {
            _logger.LogWarning("Concurrent transaction rejected. TraceId={TraceId}", context.TraceIdentifier);
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.ConcurrencyConflict);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            _logger.LogWarning(exception, "Optimistic concurrency conflict.");
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.ConcurrencyConflict);
        }
        catch (DbUpdateException exception) when (IsTrainingSiteUniqueConflict(exception))
        {
            _logger.LogWarning("Training site code or external key already exists. TraceId={TraceId}", context.TraceIdentifier);
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.SiteCodeAlreadyExists);
        }
        catch (DbUpdateException exception) when (IsCertificationSchemeUniqueConflict(exception))
        {
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.CertificationSchemeAlreadyExists);
        }
        catch (DbUpdateException exception) when (IsDeaStructureUniqueConflict(exception))
        {
            _logger.LogWarning("Concurrent DEA structure initialization. TraceId={TraceId}", context.TraceIdentifier);
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.DeaStructureChanged);
        }
        // The first attendance write may race against another transaction which
        // inserts the same session sheet. Preserve the database's unique index as
        // final arbiter, and expose a retryable conflict rather than a generic 500.
        catch (DbUpdateException exception) when (
            exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && ((pg.TableName?.Equals("attendance_sheets", StringComparison.OrdinalIgnoreCase) ?? false)
                || (pg.ConstraintName?.Contains("attendance_sheets", StringComparison.OrdinalIgnoreCase) ?? false)))
        {
            _logger.LogWarning(exception, "Concurrent attendance sheet initialization.");
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.ConcurrencyConflict);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && string.Equals(pg.ConstraintName, "ux_signature_source_revision", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(exception, "Concurrent signature draft creation.");
            await WriteAsync(context, StatusCodes.Status409Conflict, ErrorKeys.SignatureDuplicateSource);
        }
        // Database unique indexes are the final arbiter when two HTTP requests
        // pass the application-level duplicate check concurrently.
        catch (DbUpdateException exception) when (
            exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && EnrollmentJuryUniqueConflict.TryResolve(pg.ConstraintName, out _))
        {
            var pgs = (Npgsql.PostgresException)exception.InnerException!;
            EnrollmentJuryUniqueConflict.TryResolve(pgs.ConstraintName, out var errorKey);
            _logger.LogWarning(exception, "Concurrent jury assignment or enrollment rejected by unique index.");
            await WriteAsync(context, StatusCodes.Status409Conflict, errorKey);
        }
        // Enforce single active director per organization even for concurrent requests.
        // These are the two exact index names created by the IAM-02 bloc-3 migration.
        catch (DbUpdateException exception) when (
            exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && (string.Equals(pg.ConstraintName, "UX_organization_direction_one_active_per_organization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(pg.ConstraintName, "UX_site_direction_one_active_per_organization", StringComparison.OrdinalIgnoreCase)))
        {
            var directionPg = (Npgsql.PostgresException)exception.InnerException!;
            var key = string.Equals(directionPg.ConstraintName, "UX_organization_direction_one_active_per_organization", StringComparison.OrdinalIgnoreCase)
                ? "ACCESS_ORGANIZATION_DIRECTION_ALREADY_ASSIGNED"
                : "ACCESS_SITE_DIRECTION_ALREADY_ASSIGNED";
            _logger.LogWarning(exception, "Concurrent active direction assignment rejected by database constraint {ConstraintName}.", directionPg.ConstraintName);
            await WriteAsync(context, StatusCodes.Status409Conflict, key);
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(exception, "Unauthorized operation.");
            await WriteAsync(context, StatusCodes.Status403Forbidden, ErrorKeys.Forbidden);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Unhandled request exception. TraceId={TraceId}", context.TraceIdentifier);
            await WriteAsync(context, StatusCodes.Status500InternalServerError, ErrorKeys.Unexpected);
        }
    }

    private static bool TryResolveEnrollmentJuryConflict(DbUpdateException exception, out string errorKey)
    {
        errorKey = string.Empty;
        return exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && EnrollmentJuryUniqueConflict.TryResolve(pg.ConstraintName, out errorKey);
    }

    private static bool IsSerializableConflict(Exception exception)
    {
        var pg = exception as Npgsql.PostgresException
            ?? (exception as DbUpdateException)?.InnerException as Npgsql.PostgresException;
        return pg?.SqlState == Npgsql.PostgresErrorCodes.SerializationFailure;
    }

    private static bool IsCertificationSchemeUniqueConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && string.Equals(pg.ConstraintName, "IX_schemes_ReferentialVersionId_Code", StringComparison.OrdinalIgnoreCase);

    private static bool IsDeaStructureUniqueConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && string.Equals(pg.ConstraintName, "IX_dea_referential_structures_referential_version_id", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrainingSiteUniqueConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException pg
            && pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && (string.Equals(pg.TableName, "training_sites", StringComparison.OrdinalIgnoreCase)
                || (pg.ConstraintName?.Contains("training_sites", StringComparison.OrdinalIgnoreCase) ?? false));

    private static Exception UnwrapDomainRelay(DomainRelayException exception)
    {
        Exception current = exception;
        // Only unwrap the known mediator wrapper. Never map unrelated exceptions
        // by guessing from their message or their deepest inner exception.
        for (var depth = 0; depth < 16 && current is DomainRelayException relay && relay.InnerException is not null; depth++)
            current = relay.InnerException;
        return current;
    }

    private static async Task WriteAsync(HttpContext context, int statusCode, string code, IReadOnlyDictionary<string, object?>? parameters = null, IReadOnlyDictionary<string, string[]>? errors = null)
    {
        if (context.Response.HasStarted)
            throw new InvalidOperationException("Cannot write an API error after the response has started.");
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        var response = new ApiErrorResponse(code, statusCode, context.TraceIdentifier, parameters, errors);
        await context.Response.WriteAsJsonAsync(response);
    }
}
