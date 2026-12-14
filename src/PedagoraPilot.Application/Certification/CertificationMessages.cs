using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Application.Certification;
public sealed record GetCertificationSchemesQuery(Guid? ReferentialVersionId) : IRequest<IReadOnlyCollection<CertificationSchemeDto>>;
public sealed record GetCertificationExamSessionsQuery(CohortId? CohortId) : IRequest<IReadOnlyCollection<CertificationExamSessionDto>>;
public sealed record GetCertificationJuryAssignmentsQuery(CertificationExamSessionId SessionId) : IRequest<IReadOnlyCollection<JuryAssignmentDto>>;
public sealed record GetCertificationCandidatesQuery(CertificationExamSessionId SessionId) : IRequest<IReadOnlyCollection<CertificationCandidateDto>>;
public sealed record CreateCertificationExamSessionCommand(CohortId CohortId, CertificationSchemeId SchemeId, string Title, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc, string? Venue) : ICommand<CertificationExamSessionDto>, ISerializableTransactionalRequest;
public sealed record PlanCertificationExamSessionCommand(CertificationExamSessionId SessionId) : ICommand<CertificationExamSessionDto>;
public sealed record StartCertificationExamSessionCommand(CertificationExamSessionId SessionId) : ICommand<CertificationExamSessionDto>;
public sealed record RegisterCohortCandidatesCommand(CertificationExamSessionId SessionId) : ICommand<int>;
public sealed record EvaluateCertificationEligibilityCommand(CertificationCandidateId CandidateId, bool Eligible, IReadOnlyCollection<string> Blockers) : ICommand<CertificationCandidateDto>;
public sealed record RecordCertificationAssessmentCommand(CertificationCandidateId CandidateId, CertificationStepDefinitionId StepDefinitionId, string JuryDisplayName, string Outcome, decimal? Score, string? Comment, string? AuditReason = null) : ICommand<CertificationCandidateDto>;
public sealed record RecordCertificationAssessmentBatchCommand(CertificationCandidateId CandidateId, IReadOnlyCollection<RecordCertificationAssessmentRequest>? Assessments, bool Finalize, string? AuditReason = null) : ICommand<CertificationCandidateDto>;
public sealed record RecordCertificationDecisionCommand(CertificationCandidateId CandidateId, string Decision, string? Comment) : ICommand<CertificationCandidateDto>;
public sealed record PublishCertificationResultsCommand(CertificationExamSessionId SessionId) : ICommand<CertificationExamSessionDto>;
public sealed record AssignJuryCommand(CertificationExamSessionId SessionId, Guid AuthGateUserId, string DisplayName, string Role) : ICommand<JuryAssignmentDto>, ISerializableTransactionalRequest;

public sealed record CreateCertificationSchemeCommand(Guid ReferentialVersionId, string Code, string Name) : ICommand<CertificationSchemeDto>;
public sealed record AddCertificationUnitCommand(CertificationSchemeId SchemeId, string Code, string Title, int SortOrder) : ICommand<CertificationSchemeDto>;
public sealed record AddCertificationStepCommand(CertificationSchemeId SchemeId, Guid? UnitId, string Code, string Title, string Kind, int DurationMinutes, int SortOrder) : ICommand<CertificationSchemeDto>;
public sealed record PublishCertificationSchemeCommand(CertificationSchemeId SchemeId, DateOnly EffectiveFrom, DateOnly? EffectiveTo) : ICommand<CertificationSchemeDto>;

public sealed record UpdateCertificationUnitCommand(CertificationSchemeId SchemeId, Guid UnitId, UpdateCertificationUnitRequest Request) : ICommand<CertificationSchemeDto>;
public sealed record UpdateCertificationStepCommand(CertificationSchemeId SchemeId, Guid StepId, UpdateCertificationStepRequest Request) : ICommand<CertificationSchemeDto>;
public sealed record RemoveCertificationUnitCommand(CertificationSchemeId SchemeId, Guid UnitId, long ExpectedVersion) : ICommand<CertificationSchemeDto>;
public sealed record RemoveCertificationStepCommand(CertificationSchemeId SchemeId, Guid StepId, long ExpectedVersion) : ICommand<CertificationSchemeDto>;

public sealed record UpdateCertificationSchemeCommand(CertificationSchemeId SchemeId, UpdateCertificationSchemeRequest Request) : ICommand<CertificationSchemeDto>;
public sealed record DuplicateCertificationSchemeCommand(CertificationSchemeId SchemeId, DuplicateCertificationSchemeRequest Request) : ICommand<CertificationSchemeDto>;
public sealed record DeleteCertificationSchemeCommand(CertificationSchemeId SchemeId, long ExpectedVersion) : ICommand<bool>, ISerializableTransactionalRequest;
public sealed record ArchiveCertificationSchemeCommand(CertificationSchemeId SchemeId, long ExpectedVersion) : ICommand<CertificationSchemeDto>, ISerializableTransactionalRequest;
