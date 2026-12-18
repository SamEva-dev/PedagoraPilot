using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Training.Delivery;

// Call only after tenant, contextual management and cohort-assignment checks.
// Operational execution is distinct from scheduling, reassignment and cancellation.
internal static class SessionExecutionAccess
{
    internal static async Task EnsureCanExecuteAsync(TrainingSession session, ICurrentUser current,
        IOrganizationMemberRepository members, ICohortTrainerAssignmentRepository assignments, CancellationToken ct)
    {
        if (!current.IsAuthenticated || current.UserId is not Guid userId ||
            LearnerSelfAccess.Applies(current) || !current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        if (current.HasPermission(PedagoraPilotPermissionCodes.Sessions.AssignTrainer) ||
            string.IsNullOrWhiteSpace(session.TrainerAuthGateUserId) ||
            string.Equals(session.TrainerAuthGateUserId, userId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return;

        // A colleague can execute only in their actual current tenant and assigned cohort.
        // Never grant shared write access from a JWT role or readable promotion alone.
        if (current.OrganizationId != session.OrganizationId ||
            (session.Type == TrainingSessionType.Driving && !current.HasPermission(PedagoraPilotPermissionCodes.Driving.Manage)))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        var roles = await members.GetRoleCodesAsync(session.OrganizationId, userId, ct);
        if (!roles.Contains("PedagoraPilot.Trainer"))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        var assignment = await assignments.GetByUserAndCohortAsync(session.OrganizationId, userId, session.CohortId, false, ct);
        if (assignment?.IsActive != true)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    internal static bool CanOpenAttendance(TrainingSession session, ICurrentUser current)
    {
        if (!current.HasPermission(PedagoraPilotPermissionCodes.Attendance.View)) return false;
        try
        {
            // The attendance feature retains its own existing permissions.
            CreateTrainingSessionCommandHandler.EnsureTrainerCanView(session, current);
            return true;
        }
        catch (ForbiddenApplicationException) { return false; }
    }
}
