using System.Text.Json;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Contracts.DistanceLearning;
using PedagoraPilot.Contracts.Documents;
using PedagoraPilot.Contracts.Learning;
using PedagoraPilot.Contracts.Training;
using PedagoraPilot.Contracts.Workplace;
using PedagoraPilot.Contracts.Workspace;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Application.Certification;
using PedagoraPilot.Application.Documents;
using PedagoraPilot.Application.Training.Cohorts;
using PedagoraPilot.Application.Catalog.Programs;
using PedagoraPilot.Application.Organizations.Sites;

namespace PedagoraPilot.Application.Abstractions.Audit;

public sealed record AuditBusinessMetadata(int Version, string? EntityLabel, string[] ActorRoles)
{
    public bool HasStructuredChanges { get; init; }
    public string? Reason { get; init; }
    public Dictionary<Guid, string>? SubjectLabels { get; init; }
}
public sealed record AuditTarget(string? Id, string? Label);

/// <summary>Explicit allowlist. Never serialize requests, responses, tokens, contact details or meeting URLs.</summary>
public static class AuditBusinessEvent
{
    private static readonly Dictionary<string, string[]> Groups = new(StringComparer.Ordinal)
    {
        ["access"] = ["CancelAccessInvitationCommand", "CreateAccessInvitationCommand", "SyncOrganizationMemberCommand"],
        ["attendance"] = ["SaveAttendanceCommand"],
        ["catalog"] = ["AssignProgramResponsibleCommand", "ChangeProgramStatusCommand", "CreateProgramCommand", "DeleteProgramCommand", "SetProgramOfferingCommand", "UpdateProgramCommand"],
        ["certification"] = ["UpdateCertificationSchemeCommand", "DuplicateCertificationSchemeCommand", "DeleteCertificationSchemeCommand", "ArchiveCertificationSchemeCommand", "AddCertificationStepCommand", "AddCertificationUnitCommand", "AssignJuryCommand", "CreateCertificationExamSessionCommand", "CreateCertificationSchemeCommand", "EvaluateCertificationEligibilityCommand", "PlanCertificationExamSessionCommand", "PublishCertificationResultsCommand", "PublishCertificationSchemeCommand", "RecordCertificationAssessmentBatchCommand", "RecordCertificationAssessmentCommand", "RecordCertificationDecisionCommand", "RegisterCohortCandidatesCommand", "StartCertificationExamSessionCommand"],
        ["cohorts"] = ["CreateCohortCommand", "DeleteCohortCommand", "ReassignCohortManagerCommand", "UpdateCohortCommand"],
        ["distance"] = ["AddDistanceParticipantCommand", "ChangeDistanceSessionStatusCommand", "CreateAsyncLearningModuleCommand", "CreateDistanceLearningSessionCommand", "UpdateAsyncModuleProgressCommand", "UpdateDistanceAttendanceCommand"],
        ["documents"] = ["DeleteDocumentCommand", "ReplaceDocumentVersionCommand", "UpdateDocumentMetadataCommand", "UploadDocumentCommand"],
        ["learners"] = ["ChangeEnrollmentStatusCommand", "EnrollLearnerCommand", "UpdateLearnerContactCommand"],
        ["learning"] = ["CreateCompetencyDefinitionCommand", "CreatePedagogicalTopicCommand", "DeleteCompetencyDefinitionCommand", "DeletePedagogicalTopicCommand", "EvaluateCompetencyCommand", "ImportTpEcsr58TopicsCommand", "RecordDrivingEvaluationCommand", "SaveTopicPreparationCommand", "UpdateCompetencyDefinitionCommand", "UpdatePedagogicalTopicCommand", "UpdateTopicProgressCommand"],
        ["organization"] = ["CompleteOrganizationOnboardingCommand", "CreateTrainingSiteCommand", "DeleteTrainingSiteCommand", "ProvisionOrganizationCommand", "SetOrganizationVerificationStatusCommand", "SubmitOrganizationVerificationCommand", "UpdateOrganizationAdministrationCommand", "UpdateOrganizationCommercialStateCommand", "UpdateTrainingSiteCommand"],
        ["referentials"] = ["ArchiveReferentialVersionCommand", "CreateReferentialVersionCommand", "PublishReferentialVersionCommand", "SaveDeaStructureDraftCommand"],
        ["signatures"] = ["CreateDailyObservationSummaryCommand", "CreateSignatureDraftCommand", "MarkSignatureViewedCommand", "RemindSignatureCommand", "RequestAttendanceSignatureCommand", "RequestObservationSignatureCommand", "RequestSignatureBatchCommand", "RespondAttendanceSignatureCommand", "RespondObservationSignatureCommand"],
        ["training"] = ["BeginSessionPerformanceCommand", "EndSessionPerformanceCommand", "AssessSessionPerformanceCommand", "CancelTrainingSessionCommand", "CompleteTrainingSessionCommand", "StartTrainingSessionCommand", "CreateTrainingSessionCommand", "UpdateTrainingSessionCommand"],
        ["workforce"] = ["CreateRemoteWorkCommand", "DecideRemoteWorkCommand", "UpdateRemoteWorkActivityCommand"],
        ["workplace"] = ["ChangeWorkplaceLifecycleCommand", "CreateWorkplacePeriodCommand", "ReassignWorkplaceTutorCommand", "RecordWorkplaceEvaluationCommand", "SubmitTutorEvaluationCommand", "UpdateTutorActivityCommand", "UpdateTutorHoursCommand", "UpdateWorkplaceActivityCommand", "UpdateWorkplaceDocumentCommand", "UpdateWorkplaceHoursCommand", "UpdateWorkplacePeriodCommand"],
    };
    private static readonly Dictionary<string, string> CategoriesByAction = Groups
        .SelectMany(group => group.Value.Select(action => (Action: action, Category: group.Key)))
        .ToDictionary(x => x.Action, x => x.Category, StringComparer.Ordinal);

    public static string Category(string action) => CategoriesByAction.GetValueOrDefault(action, "other");
    public static bool IsKnownCategory(string category) => category == "other" || Groups.ContainsKey(category);
    public static string[] ActionsForCategory(string category) => category == "other"
        ? CategoriesByAction.Keys.ToArray()
        : Groups.TryGetValue(category, out var actions) ? actions.ToArray() : [];

    // Existing action codes remain stable; the UI translates these keys, not raw command names.
    public static string ActionKey(string action) => Category(action) == "other"
        ? "audit.actions.other" : "audit.actions." + action;

    public static AuditTarget Target(object? request, object? response) => response switch
    {
        DocumentDto x => Make(x.Id, x.Title),
        CohortDto x => Make(x.Id, x.Name),
        TrainingProgramDto x => Make(x.Id, x.Name),
        WorkspaceSiteDto x => Make(x.Id, x.Name),
        WorkspaceOrganizationDto x => Make(x.Id, x.Name),
        ReferentialVersionDto x => Make(x.Id, x.Name + " · " + x.Version),
        ProgramOfferingDto x => Make(x.Id, null),
        TrainingSessionDto x => Make(x.Id, x.Title),
        SessionExecutionDto x => Make(x.Session.Id, x.Session.Title),
        AttendanceSheetDto x => Make(x.Id, null),
        DistanceLearningSessionDto x => Make(x.Id, x.Title),
        AsyncLearningModuleDto x => Make(x.Id, x.Title),
        WorkplacePeriodDto x => Make(x.Id, x.LearnerDisplayName + " · " + x.Company),
        LearnerDto x => Make(x.EnrollmentId, x.DisplayName),
        CompetencyDefinitionDto x => Make(x.Id, x.Title),
        LearnerCompetencyDto x => Make(x.Id, x.Title),
        PedagogicalTopicDto x => Make(x.Id, x.Title),
        CertificationSchemeDto x => Make(x.Id, x.Name),
        CertificationExamSessionDto x => Make(x.Id, x.Title),
        CertificationCandidateDto x => Make(x.Id, null),
        CreateAccessInvitationResult x => Make(x.Id, x.FirstName + " " + x.LastName),
        _ => request switch
        {
            DeleteCertificationSchemeCommand x => Make(x.SchemeId.Value, null),
            DeleteDocumentCommand x => Make(x.DocumentId.Value, null),
            DeleteCohortCommand x => Make(x.Id.Value, null),
            DeleteProgramCommand x => Make(x.Id, null),
            DeleteTrainingSiteCommand x => Make(x.SiteId, null),
            CancelAccessInvitationCommand x => Make(x.InvitationId, null),
            _ => new(null, null)
        }
    };

    public static string Encode(string? label, IEnumerable<string> roles, AuditDelta? delta = null, object? response = null)
    {
        var metadata = new AuditBusinessMetadata(1, Bound(label, 300), roles.Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 200)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).Take(32).ToArray())
        { HasStructuredChanges = delta?.Changes.Length > 0, Reason = delta?.Reason, SubjectLabels = SubjectLabels(response, delta) };
        var json = JsonSerializer.Serialize(metadata);
        // Never exceed the decoder's bound merely by adding display labels.
        if (json.Length > 16000) json = JsonSerializer.Serialize(metadata with { SubjectLabels = null });
        if (json.Length > 16000) json = JsonSerializer.Serialize(metadata with { SubjectLabels = null, ActorRoles = [] });
        return json;
    }

    private static Dictionary<Guid, string>? SubjectLabels(object? response, AuditDelta? delta)
    {
        if (response is not AttendanceSheetDto sheet || delta is null) return null;
        var subjects = delta.Changes.Select(x => x.SubjectId).ToHashSet();
        return sheet.Entries.Where(x => subjects.Contains(x.EnrollmentId) && !string.IsNullOrWhiteSpace(x.DisplayName))
            .GroupBy(x => x.EnrollmentId).Take(60).ToDictionary(x => x.Key, x => Bound(x.First().DisplayName, 100)!);
    }

    public static AuditBusinessMetadata? Decode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16000) return null;
        try
        {
            var value = JsonSerializer.Deserialize<AuditBusinessMetadata>(json);
            return value is { Version: 1, ActorRoles: not null } ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public static bool MissingName(string? name) => string.IsNullOrWhiteSpace(name) || Guid.TryParse(name, out _);
    private static AuditTarget Make(Guid id, string? label) => new(id == Guid.Empty ? null : id.ToString(), Bound(label, 300));
    private static string? Bound(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, max)];
}
