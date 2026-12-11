using PedagoraPilot.Application.Certification;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Domain.Certification;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class CertificationVisibilityFix07ATests
{
    [Theory]
    [InlineData(CertificationExamSessionStatus.Draft, "Registered")]
    [InlineData(CertificationExamSessionStatus.Planned, "Eligible")]
    [InlineData(CertificationExamSessionStatus.InProgress, "AssessmentsValidated")]
    [InlineData(CertificationExamSessionStatus.Completed, "Completed")]
    [InlineData(CertificationExamSessionStatus.Cancelled, "Completed")]
    [InlineData(CertificationExamSessionStatus.Published, "Completed")]
    [InlineData(CertificationExamSessionStatus.Completed, "Published")]
    public void Student_projection_hides_confidential_results_until_both_records_are_published(
        CertificationExamSessionStatus sessionStatus, string candidateStatus)
    {
        var original = Candidate(candidateStatus);
        var result = Project(original, sessionStatus);
        Assert.Equal("Pending", result.Decision);
        Assert.Null(result.DecisionComment);
        Assert.Null(result.DecisionAtUtc);
        Assert.Empty(result.Assessments);
        Assert.Equal(original.Id, result.Id);
        Assert.Equal(original.FirstName, result.FirstName);
        Assert.Equal(original.Eligible, result.Eligible);
        Assert.Equal("Obtained", original.Decision);
        Assert.Single(original.Assessments);
    }

    [Fact]
    public void Published_session_and_candidate_preserve_actual_result()
    {
        var original = Candidate("Published");
        Assert.Same(original, Project(original, CertificationExamSessionStatus.Published));
    }

    private static CertificationCandidateDto Candidate(string status) => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), status, true, "Obtained", "Confidential",
        DateTime.UtcNow, new[] { new CertificationAssessmentDto(Guid.NewGuid(), Guid.NewGuid(),
            "Jury QA", "Passed", 90m, "Confidential", DateTimeOffset.UtcNow) })
        { FirstName = "QA", LastName = "Candidate" };

    private static CertificationCandidateDto Project(CertificationCandidateDto dto, CertificationExamSessionStatus status)
    {
        var type = typeof(GetCertificationCandidatesQueryHandler).Assembly.GetType(
            "PedagoraPilot.Application.Certification.CertificationActorAccess", throwOnError: true)!;
        return (CertificationCandidateDto)type.GetMethod("ApplyStudentResultVisibility")!
            .Invoke(null, new object[] { dto, status })!;
    }
}
