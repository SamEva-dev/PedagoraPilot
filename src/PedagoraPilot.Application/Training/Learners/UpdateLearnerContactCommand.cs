using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Application.Training.Learners;

public sealed record UpdateLearnerContactCommand(EnrollmentId EnrollmentId, string? Phone, DateOnly? BirthDate) : ICommand<LearnerDto>;

public sealed class UpdateLearnerContactCommandValidator : AbstractValidator<UpdateLearnerContactCommand>
{
    public UpdateLearnerContactCommandValidator()
    {
        RuleFor(x => x.EnrollmentId).Must(x => !x.IsEmpty);
        RuleFor(x => x.Phone).MaximumLength(40);
        RuleFor(x => x.BirthDate).Must(x => !x.HasValue || x.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
            .WithMessage("LEARNER_CONTACT_BIRTH_DATE_INVALID");
    }
}

public sealed class UpdateLearnerContactCommandHandler(
    IEnrollmentRepository enrollments, ICohortRepository cohorts, IProgramOfferingRepository offerings,
    ILearnerProfileRepository profiles, IPersonRepository people, IOrganizationMemberRepository members,
    IObjectMapper mapper, ICurrentUser current) : IRequestHandler<UpdateLearnerContactCommand, LearnerDto>
{
    public async Task<LearnerDto> Handle(UpdateLearnerContactCommand request, CancellationToken ct)
    {
        var enrollment = await enrollments.GetByIdAsync(request.EnrollmentId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
        TenantScope.Ensure(current, enrollment.OrganizationId);
        if (LearnerSelfAccess.Applies(current)) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        await LearnerContextualAccess.EnsureEnrollmentAsync(enrollment, cohorts, offerings, current, manage: true, ct);
        var profile = await profiles.GetByIdAsync(enrollment.LearnerProfileId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
        var person = await people.GetByIdAsync(profile.PersonId, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.PersonNotFound);
        // Person is shared globally. Never let a tenant edit another tenant's contact data.
        var linked = await enrollments.Query(false).Where(x => x.LearnerProfileId == profile.Id).ToListAsync(ct);
        if (linked.Any(x => x.OrganizationId != enrollment.OrganizationId))
            throw new ConflictApplicationException("LEARNER_CONTACT_SHARED_PROFILE");
        if (profile.AuthGateUserId.HasValue && await members.Query(false).AnyAsync(x =>
            x.AuthGateUserId == profile.AuthGateUserId.Value && x.OrganizationId != enrollment.OrganizationId, ct))
            throw new ConflictApplicationException("LEARNER_CONTACT_SHARED_PROFILE");
        foreach (var other in linked)
            await LearnerContextualAccess.EnsureEnrollmentAsync(other, cohorts, offerings, current, manage: true, ct);
        person.UpdateLearnerContact(request.Phone, request.BirthDate, enrollment.OrganizationId);
        return LearnerDtoFactory.Create(enrollment, profile, person, mapper);
    }
}
