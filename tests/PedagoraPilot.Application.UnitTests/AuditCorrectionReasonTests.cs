using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;
public sealed class AuditCorrectionReasonTests
{
    private static readonly Guid Subject = Guid.NewGuid();
    private static AuditFieldValue Value(string field, string? value) => new(Subject, field, value);
    [Fact] public void Initial_recording_needs_no_reason() => Assert.Null(AuditCorrectionReason.Validate(null, [], [Value("attendance.status", "Present")], "attendance."));
    [Fact] public void Unchanged_value_needs_no_reason() => Assert.Null(AuditCorrectionReason.Validate(null, [Value("attendance.status", "Present")], [Value("attendance.status", "Present")], "attendance."));
    [Fact] public void Correction_requires_reason() => Assert.Throws<ValidationApplicationException>(() => AuditCorrectionReason.Validate("  ", [Value("attendance.status", "Absent")], [Value("attendance.status", "Present")], "attendance."));
    [Fact] public void Explicit_reason_is_trimmed() => Assert.Equal("Correction", AuditCorrectionReason.Validate(" Correction ", [Value("certification.outcome", "Failed")], [Value("certification.outcome", "Passed")], "certification."));
    [Fact] public void Reason_length_is_bounded() => Assert.Throws<ValidationApplicationException>(() => AuditCorrectionReason.Validate(new string('x', 501), [], [], "attendance."));
    [Fact] public void Excluded_fields_do_not_require_reason() => Assert.Null(AuditCorrectionReason.Validate(null, [Value("certification.status", "InProgress")], [Value("certification.status", "AssessmentsValidated")], "certification.", x => x.Field == "certification.status"));
}
