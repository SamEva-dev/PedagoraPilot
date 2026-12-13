using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Catalog;
using PedagoraPilot.Domain.Audit;
using PedagoraPilot.Domain.Catalog;

namespace PedagoraPilot.Application.Catalog.Referentials;

// Transactional command: the standard UnitOfWorkBehavior commits both the state change
// and append-only audit entry together. This route is NOT part of the normal learner UI.
public sealed record ArchiveReferentialVersionCommand(Guid VersionId, string ExpectedVersionLabel, string Reason, DateOnly EffectiveTo)
    : ICommand<ReferentialVersionDto>, ISerializableTransactionalRequest;

public sealed class ArchiveReferentialVersionCommandHandler(
    IReferentialVersionRepository versions,
    IReferentialRepository referentials,
    ITrainingProgramRepository programs,
    ICertificationSchemeRepository schemes,
    ICompetencyDefinitionRepository competencies,
    IPedagogicalTopicRepository topics,
    ICohortRepository cohorts,
    IWorkplaceActivityDefinitionRepository activities,
    IWorkplaceDocumentRequirementRepository requirements,
    IWorkplacePeriodRepository periods,
    IAuditEntryRepository audit,
    ICurrentUser current)
    : IRequestHandler<ArchiveReferentialVersionCommand, ReferentialVersionDto>
{
    public async Task<ReferentialVersionDto> Handle(ArchiveReferentialVersionCommand request, CancellationToken ct)
    {
        // Stronger than Publish permission: administrative remediation is platform-only.
        if (!current.IsAuthenticated || !current.IsPlatformAdministrator)
            throw new ForbiddenApplicationException("REFERENTIAL_ARCHIVE_ADMIN_ONLY");
        var reason = request.Reason?.Trim();
        if (request.VersionId == Guid.Empty || string.IsNullOrWhiteSpace(request.ExpectedVersionLabel)
            || string.IsNullOrWhiteSpace(reason) || reason.Length < 20)
            throw new ValidationApplicationException("REFERENTIAL_ARCHIVE_REASON_REQUIRED");

        var version = await versions.GetByIdAsync(request.VersionId, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialVersionNotFound);
        var referential = await referentials.GetByIdAsync(version.ReferentialId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ReferentialNotFound);
        var program = await programs.GetByIdAsync(referential.ProgramId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ProgramNotFound);

        if (!string.Equals(version.VersionLabel, request.ExpectedVersionLabel.Trim(), StringComparison.Ordinal))
            throw new ConflictApplicationException("REFERENTIAL_ARCHIVE_LABEL_MISMATCH");
        if (version.Status != ReferentialVersionStatus.Active)
            throw new ConflictApplicationException("REFERENTIAL_ARCHIVE_NOT_ACTIVE");
        if (request.EffectiveTo < version.EffectiveFrom || request.EffectiveTo > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new ValidationApplicationException("REFERENTIAL_ARCHIVE_DATE_INVALID");

        var id = version.Id;
        if (await schemes.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await competencies.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await topics.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await cohorts.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await activities.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await requirements.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct)
            || await periods.Query(false).AnyAsync(x => x.ReferentialVersionId == id, ct))
            throw new ConflictApplicationException("REFERENTIAL_ARCHIVE_DEPENDENCIES_PRESENT");

        var before = System.Text.Json.JsonSerializer.Serialize(new
        {
            version.Id, version.ReferentialId, version.VersionLabel,
            Status = version.Status.ToString(), version.EffectiveTo
        });
        version.Archive(request.EffectiveTo);
        var after = System.Text.Json.JsonSerializer.Serialize(new
        {
            version.Id, version.ReferentialId, version.VersionLabel,
            Status = version.Status.ToString(), version.EffectiveTo
        });
        await audit.AddAsync(AuditEntry.Create(
            program.OrganizationId, current.UserId, current.DisplayName,
            "ReferentialVersionAdministrativeArchive", "ReferentialVersion", id.ToString(),
            $"/api/v1/admin/referential-versions/{id}/archive", null, null, null,
            before, after,
            System.Text.Json.JsonSerializer.Serialize(new { Reason = reason,
                Confirmation = request.ExpectedVersionLabel.Trim(), request.EffectiveTo })), ct);

        return GetReferentialsQueryHandler.ToDto(version, referential, program);
    }
}
