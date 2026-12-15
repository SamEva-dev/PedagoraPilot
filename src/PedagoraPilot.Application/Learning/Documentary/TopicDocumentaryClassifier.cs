using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;

namespace PedagoraPilot.Application.Learning.Documentary;

/// <summary>Resolve metadata for an already authorized referential version, not for a client-supplied theme number.
/// This internal read path never grants access; callers must retain their existing tenant/cohort checks.</summary>
public sealed class TopicDocumentaryClassifier(TopicDocumentaryCatalog catalog,
    IReferentialVersionRepository versions, IReferentialRepository referentials,
    ITrainingProgramRepository programs, IProgramFamilyRepository families)
{
    public async Task<TopicDocumentaryScope?> ForVersionAsync(Guid versionId, CancellationToken ct)
    {
        var identity = await (from version in versions.Query(false)
                              join referential in referentials.Query(false) on version.ReferentialId equals referential.Id
                              join program in programs.Query(false) on referential.ProgramId equals program.Id
                              join family in families.Query(false) on program.FamilyId equals family.Id
                              where version.Id == versionId
                              select new { Family = family.Code, version.CertificationCode }).SingleOrDefaultAsync(ct);
        if (identity is null) return null;
        var profile = catalog.FindProfile(identity.Family, identity.CertificationCode, versionId);
        return profile is null ? null : new TopicDocumentaryScope(versionId, profile);
    }
}
