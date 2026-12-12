using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PedagoraPilot.Contracts.Reporting;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Workplace;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.DistanceLearning;

namespace PedagoraPilot.Application.Abstractions.Audit;

// Scoped to the request service provider; keyed by the exact command instance.
// A nested command cannot consume its parent's changes.
public sealed class AuditChangeCapture
{
    private readonly ConditionalWeakTable<object, AuditDelta> _pending = new();
    public void Record(object command, IEnumerable<AuditFieldValue> before, IEnumerable<AuditFieldValue> after, string? reason = null)
    {
        var old = before.ToDictionary(x => (x.SubjectId, x.Field));
        var next = after.ToDictionary(x => (x.SubjectId, x.Field));
        var keys = old.Keys.Union(next.Keys).OrderBy(x => x.SubjectId).ThenBy(x => x.Field, StringComparer.Ordinal);
        var changes = keys.Select(k => new AuditFieldChange(k.SubjectId, k.Field,
            old.GetValueOrDefault(k)?.Value, next.GetValueOrDefault(k)?.Value))
            .Where(x => x.Before != x.After).ToArray();
        _pending.Add(command, new AuditDelta(changes, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 500)]));
    }
    public AuditDelta? Take(object command)
    {
        if (!_pending.TryGetValue(command, out var delta)) return null;
        _pending.Remove(command);
        return delta;
    }
    public static AuditFieldValue Field(Guid id, string field, object? value) => new(id, field,
        value switch { null => null, DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture), _ => value.ToString() });
    public static AuditFieldValue[] Attendance(AttendanceSheet? sheet, IEnumerable<Guid> selected) =>
        sheet?.Entries.Where(x => selected.Contains(x.EnrollmentId.Value)).SelectMany(x => new[] {
            Field(x.EnrollmentId.Value,"attendance.status",x.Status), Field(x.EnrollmentId.Value,"attendance.presentMinutes",x.PresentMinutes),
            Field(x.EnrollmentId.Value,"attendance.arrival",x.ArrivalAtUtc), Field(x.EnrollmentId.Value,"attendance.departure",x.DepartureAtUtc),
            Field(x.EnrollmentId.Value,"attendance.catchupMinutes",x.CatchupMinutes), Field(x.EnrollmentId.Value,"attendance.addToCatchup",x.AddToCatchup) }).ToArray() ?? [];
    public static AuditFieldValue[] Competency(LearnerCompetencyRecord? x) => x is null ? [] : [
        Field(x.Id.Value,"competency.level",x.Level), Field(x.Id.Value,"competency.score",x.Score) ];
    public static AuditFieldValue[] Workplace(WorkplacePeriod x) => [
        Field(x.Id.Value,"workplace.startDate",x.StartDate), Field(x.Id.Value,"workplace.endDate",x.EndDate),
        Field(x.Id.Value,"workplace.plannedMinutes",x.PlannedMinutes), Field(x.Id.Value,"workplace.completedMinutes",x.CompletedMinutes),
        Field(x.Id.Value,"workplace.status",x.Status), Field(x.Id.Value,"workplace.trainerVisible",x.TrainerVisible) ];
    public static AuditFieldValue[] Certification(CertificationCandidate x) => new[] {
        Field(x.Id.Value,"certification.decision",x.Decision), Field(x.Id.Value,"certification.status",x.Status) }
        .Concat(x.Assessments.SelectMany(a => new[] { Field(a.StepDefinitionId.Value,"certification.outcome",a.Outcome), Field(a.StepDefinitionId.Value,"certification.score",a.Score) })).ToArray();
    public static AuditFieldValue[] Distance(DistanceParticipant? x) => x is null ? [] : [
        Field(x.Id.Value,"distance.attendance",x.Attendance), Field(x.Id.Value,"distance.connectedMinutes",x.ConnectedMinutes),
        Field(x.Id.Value,"distance.participationPercent",x.ParticipationPercent), Field(x.Id.Value,"distance.completedActivities",x.CompletedActivities),
        Field(x.Id.Value,"distance.activityCount",x.ActivityCount) ];
    public static string? Encode(AuditDelta? delta, bool before) => delta is null || delta.Changes.Length == 0 ? null :
        JsonSerializer.Serialize(delta.Changes.Select(x => new AuditFieldValue(x.SubjectId,x.Field,before ? x.Before : x.After)).ToArray());
    public static AuditFieldChange[] Decode(string? before, string? after)
    {
        if (before is null || after is null) return [];
        try {
            var a = JsonSerializer.Deserialize<AuditFieldValue[]>(before) ?? [];
            var b = JsonSerializer.Deserialize<AuditFieldValue[]>(after) ?? [];
            if (a.Any(x => x is null) || b.Any(x => x is null)) return [];
            var values = b.ToDictionary(x => (x.SubjectId,x.Field));
            return a.Where(x => values.ContainsKey((x.SubjectId,x.Field)))
                .Select(x => new AuditFieldChange(x.SubjectId,x.Field,x.Value,values[(x.SubjectId,x.Field)].Value))
                .Where(x => x.Before != x.After).ToArray();
        } catch (JsonException) { return []; } catch (ArgumentException) { return []; }
    }
}
public sealed record AuditDelta(AuditFieldChange[] Changes, string? Reason);
