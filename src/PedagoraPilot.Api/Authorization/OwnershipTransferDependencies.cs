using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;

namespace PedagoraPilot.Api.Authorization;

internal static class OwnershipTransferDependencies
{
    internal static async Task<bool> HasAsync(IServiceProvider services, Guid org, Guid userId, CancellationToken ct)
    {
        var userKey = userId.ToString("D");
        // Conservative first slice: do not change a role with even historical dependencies.
        // A learner profile is global; constrain its enrollment lookup to this organization.
        var learnerIds = services.GetRequiredService<ILearnerProfileRepository>().Query(false)
            .Where(x => x.AuthGateUserId == userId).Select(x => x.Id);
        return await services.GetRequiredService<IEnrollmentRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && learnerIds.Contains(x.LearnerProfileId), ct) ||
            await services.GetRequiredService<ICohortTrainerAssignmentRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && x.AuthGateUserId == userId, ct) ||
            await services.GetRequiredService<ICohortRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && x.PedagogicalManagerAuthGateUserId == userId, ct) ||
            await services.GetRequiredService<ITrainingProgramRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && x.ResponsibleTrainerAuthGateUserId == userId, ct) ||
            await services.GetRequiredService<ITrainingSiteRepository>().QueryByOrganization(org, false)
                .AnyAsync(x => x.ManagerAuthGateUserId == userId, ct) ||
            await services.GetRequiredService<ITrainingSessionRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && x.TrainerAuthGateUserId != null && x.TrainerAuthGateUserId.ToLower() == userKey, ct) ||
            await services.GetRequiredService<IJuryAssignmentRepository>().Query(false)
                .AnyAsync(x => x.OrganizationId == org && x.AuthGateUserId == userId, ct) ||
            (await services.GetRequiredService<IWorkplaceTutorAssignmentRepository>().GetByUserAsync(org, userId, ct)).Count != 0;
    }
}
