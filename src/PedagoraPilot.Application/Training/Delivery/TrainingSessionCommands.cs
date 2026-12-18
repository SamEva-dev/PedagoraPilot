using FluentValidation;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Application.Training.Delivery;
public sealed record CreateTrainingSessionCommand(CohortId CohortId, string Type, string Modality, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string TimeZoneId, string? TrainerAuthGateUserId, string? TrainerDisplayName, string? Location, string? Objective, string? Supports, string? Comments, string AudienceMode, IReadOnlyCollection<Guid>? ParticipantEnrollmentIds, string? ExternalKey, IReadOnlyCollection<Guid>? WorkedCompetencyIds = null) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record UpdateTrainingSessionCommand(TrainingSessionId Id, string Type, string Modality, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string TimeZoneId, string? TrainerAuthGateUserId, string? TrainerDisplayName, string? Location, string? Objective, string? Supports, string? Comments, string AudienceMode, IReadOnlyCollection<Guid>? ParticipantEnrollmentIds, IReadOnlyCollection<Guid>? WorkedCompetencyIds = null) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record CancelTrainingSessionCommand(TrainingSessionId Id, string? Reason = null) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record StartTrainingSessionCommand(TrainingSessionId Id) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record CompleteTrainingSessionCommand(TrainingSessionId Id, string? Reason = null) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record ReleaseSessionParticipantCommand(TrainingSessionId Id, EnrollmentId EnrollmentId) : ICommand<TrainingSessionDto>, ISerializableTransactionalRequest;
public sealed record SaveAttendanceCommand(TrainingSessionId SessionId, IReadOnlyCollection<AttendanceEntryUpdateRequest> Entries, string? AuditReason = null, string? SessionComment = null, bool UpdateSessionComment = false) : ICommand<AttendanceSheetDto>, ISerializableTransactionalRequest;
public sealed class CreateTrainingSessionCommandValidator : AbstractValidator<CreateTrainingSessionCommand>
{
    public CreateTrainingSessionCommandValidator()
    {
        RuleFor(x => x.CohortId).Must(x => !x.IsEmpty);
        RuleFor(x => x.Type).NotEmpty();
        RuleFor(x => x.Modality).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(240);
        RuleFor(x => x.TimeZoneId).NotEmpty().MaximumLength(100);
        RuleFor(x => x.AudienceMode).NotEmpty();
        RuleFor(x => x).Must(x => x.EndsAtUtc > x.StartsAtUtc).WithMessage("SESSION_DATE_RANGE_INVALID");
    }
}

public sealed class UpdateTrainingSessionCommandValidator : AbstractValidator<UpdateTrainingSessionCommand>
{
    public UpdateTrainingSessionCommandValidator()
    {
        RuleFor(x => x.Id).Must(x => !x.IsEmpty);
        RuleFor(x => x.Type).NotEmpty();
        RuleFor(x => x.Modality).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(240);
        RuleFor(x => x.TimeZoneId).NotEmpty().MaximumLength(100);
        RuleFor(x => x.AudienceMode).NotEmpty();
        RuleFor(x => x).Must(x => x.EndsAtUtc > x.StartsAtUtc).WithMessage("SESSION_DATE_RANGE_INVALID");
    }
}

public sealed class SaveAttendanceCommandValidator : AbstractValidator<SaveAttendanceCommand>
{
    public SaveAttendanceCommandValidator()
    {
        RuleFor(x => x.SessionId).Must(x => !x.IsEmpty);
        RuleFor(x => x.Entries).NotEmpty().When(x => !x.UpdateSessionComment).WithErrorCode("ATTENDANCE_NO_ENTRIES");
        RuleFor(x => x.SessionComment).MaximumLength(4000).When(x=>x.UpdateSessionComment);
        RuleFor(x => x.Entries).Must(entries => entries is not null &&
            entries.Select(x => x.EnrollmentId).Distinct().Count() == entries.Count)
            .WithMessage("ATTENDANCE_DUPLICATE_ENROLLMENT")
            .WithErrorCode("ATTENDANCE_DUPLICATE_ENROLLMENT");
        RuleForEach(x => x.Entries).ChildRules(entry =>
        {
            entry.RuleFor(x => x.EnrollmentId).NotEmpty();
            entry.RuleFor(x => x.Status).NotEmpty();
            entry.RuleFor(x => x.PresentMinutes).GreaterThanOrEqualTo(0).When(x => x.PresentMinutes.HasValue);
            entry.RuleFor(x => x.Comment).MaximumLength(1000).WithErrorCode("ATTENDANCE_COMMENT_TOO_LONG");
        });
    }
}
