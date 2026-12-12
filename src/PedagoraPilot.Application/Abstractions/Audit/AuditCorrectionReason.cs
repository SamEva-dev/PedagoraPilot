using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;

namespace PedagoraPilot.Application.Abstractions.Audit;

public static class AuditCorrectionReason
{
    public static string? Validate(string? reason, IEnumerable<AuditFieldValue> before, IEnumerable<AuditFieldValue> after, string fieldPrefix, Func<AuditFieldValue, bool>? exclude = null)
    {
        var normalized = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (normalized?.Length > 500) throw new ValidationApplicationException(ErrorKeys.AuditReasonTooLong);
        var current = after.ToDictionary(x => (x.SubjectId, x.Field));
        var correction = before.Any(x => x.Field.StartsWith(fieldPrefix, StringComparison.Ordinal) && !(exclude?.Invoke(x) ?? false)
            && current.TryGetValue((x.SubjectId, x.Field), out var next) && x.Value != next.Value);
        if (correction && normalized is null) throw new ValidationApplicationException(ErrorKeys.AuditReasonRequired);
        return normalized;
    }
}
