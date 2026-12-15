using DomainRelay.Abstractions;
using DomainRelay.Mapping.Abstractions.Services;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Application.Learning.Documentary;
using PedagoraPilot.Contracts.Learning;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Workplace;
namespace PedagoraPilot.Application.Catalog.Referentials;
public sealed record LibraryDocument(string PeriodTypeCode, string Code, string Title, bool Mandatory, int SortOrder);
public sealed record ReferentialLibraryResult(Guid VersionId, long Revision, IReadOnlyCollection<PedagogicalTopicDto> Topics, IReadOnlyCollection<LibraryDocument> Documents);
public sealed record GetReferentialLibraryQuery(Guid VersionId) : IQuery<ReferentialLibraryResult>;
public sealed record SaveLibraryDocumentsCommand(Guid VersionId, long ExpectedRevision, IReadOnlyCollection<LibraryDocument> Documents) : ICommand<ReferentialLibraryResult>;
internal static class ReferentialLibraryAccess
{
    internal static async Task<ReferentialVersion> LoadDraft(Guid id, ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(id, true, current, versions, refs, offerings, sites, programs, ct);
        if (v.Status != ReferentialVersionStatus.Draft) throw new ConflictApplicationException(ErrorKeys.ReferentialVersionNotDraft);
        v.RegisterCompetencyChange(); // same version concurrency token as publication
        return v;
    }
    internal static async Task<PedagogicalTopicDto[]> Topics(Guid id, IPedagogicalTopicRepository topics, IObjectMapper mapper, TopicDocumentaryClassifier classification, CancellationToken ct)
    {
        var documentary = await classification.ForVersionAsync(id, ct);
        return (await topics.Query(false).Where(x => x.ReferentialVersionId == id).OrderBy(x => x.Number).ThenBy(x => x.Code).ToArrayAsync(ct)).Select(x => LearningProgressDtoFactory.Topic(x, mapper, documentary)).ToArray();
    }
    internal static LibraryDocument[] Normalize(IReadOnlyCollection<LibraryDocument>? rows)
    {
        if (rows is null || rows.Count > 200) throw new ConflictApplicationException("REFERENTIAL_LIBRARY_DOCUMENT_INVALID");
        var result = new List<LibraryDocument>();
        foreach (var row in rows)
        {
            var p = row?.PeriodTypeCode?.Trim().ToUpperInvariant(); var c = row?.Code?.Trim().ToUpperInvariant(); var t = row?.Title?.Trim();
            if (string.IsNullOrEmpty(p) || p.Length > 64 || string.IsNullOrEmpty(c) || c.Length > 100 || string.IsNullOrEmpty(t) || t.Length > 300 || row!.SortOrder < 0 || !System.Text.RegularExpressions.Regex.IsMatch(p, "^[A-Z0-9_-]+$") || !System.Text.RegularExpressions.Regex.IsMatch(c, "^[A-Z0-9_-]+$")) throw new ConflictApplicationException("REFERENTIAL_LIBRARY_DOCUMENT_INVALID");
            result.Add(new(p,c,t,row.Mandatory,row.SortOrder));
        }
        if (result.Select(x => (x.PeriodTypeCode,x.Code)).Distinct().Count() != result.Count) throw new ConflictApplicationException("REFERENTIAL_LIBRARY_DOCUMENT_INVALID");
        return result.ToArray();
    }
}
public sealed class GetReferentialLibraryQueryHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs, IPedagogicalTopicRepository topics, IWorkplaceDocumentRequirementRepository documents, IObjectMapper mapper, TopicDocumentaryClassifier classification) : IRequestHandler<GetReferentialLibraryQuery, ReferentialLibraryResult>
{
    public async Task<ReferentialLibraryResult> Handle(GetReferentialLibraryQuery r, CancellationToken ct)
    {
        var v = await RegulatoryIdentityAccess.Load(r.VersionId,false,current,versions,refs,offerings,sites,programs,ct);
        var docs = await documents.Query(false).Where(x=>x.ReferentialVersionId==v.Id && x.Active).OrderBy(x=>x.PeriodTypeCode).ThenBy(x=>x.SortOrder).Select(x=>new LibraryDocument(x.PeriodTypeCode,x.Code,x.Title,x.Mandatory,x.SortOrder)).ToArrayAsync(ct);
        return new(v.Id,v.Version,await ReferentialLibraryAccess.Topics(v.Id,topics,mapper,classification,ct),docs);
    }
}
public sealed class SaveLibraryDocumentsCommandHandler(ICurrentUser current, IReferentialVersionRepository versions, IReferentialRepository refs, IProgramOfferingRepository offerings, ITrainingSiteRepository sites, ITrainingProgramRepository programs, IProgramFamilyRepository families, IPedagogicalTopicRepository topics, IWorkplaceDocumentRequirementRepository documents, IObjectMapper mapper, TopicDocumentaryClassifier classification) : IRequestHandler<SaveLibraryDocumentsCommand, ReferentialLibraryResult>
{
    public async Task<ReferentialLibraryResult> Handle(SaveLibraryDocumentsCommand r, CancellationToken ct)
    {
        var normalized = ReferentialLibraryAccess.Normalize(r.Documents);
        var v = await ReferentialLibraryAccess.LoadDraft(r.VersionId,current,versions,refs,offerings,sites,programs,ct);
        if (v.Version - 1 != r.ExpectedRevision) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        await TrainingRequirementsAccess.EnsureGeneric(await ReferentialModulesAccess.Program(v,refs,programs,ct),families,ct);
        var old = await documents.Query(true).Where(x=>x.ReferentialVersionId==v.Id).ToArrayAsync(ct);
        foreach (var x in old.Where(x=>x.Active && !normalized.Any(y=>y.PeriodTypeCode==x.PeriodTypeCode && y.Code==x.Code))) documents.Remove(x);
        foreach (var x in normalized)
        {
            var match = old.SingleOrDefault(y=>y.PeriodTypeCode==x.PeriodTypeCode && y.Code==x.Code);
            if (match is null) await documents.AddAsync(WorkplaceDocumentRequirement.Create(v.Id,x.PeriodTypeCode,x.Code,x.Title,null,x.Mandatory,x.SortOrder),ct);
            else match.UpdateDefinition(x.Title,x.Mandatory,x.SortOrder);
        }
        return new(v.Id,v.Version,await ReferentialLibraryAccess.Topics(v.Id,topics,mapper,classification,ct),normalized);
    }
}
