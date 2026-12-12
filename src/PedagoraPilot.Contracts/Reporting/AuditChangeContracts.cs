namespace PedagoraPilot.Contracts.Reporting;

// Values are explicit business scalars, never arbitrary serialized entities.
public sealed record AuditFieldValue(Guid SubjectId, string Field, string? Value);
public sealed record AuditFieldChange(Guid SubjectId, string Field, string? Before, string? After)
{
    public string? SubjectLabel { get; init; }
}
