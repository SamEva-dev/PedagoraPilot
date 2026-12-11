using PedagoraPilot.Domain.Common;

namespace PedagoraPilot.Domain.Identifiers;

public readonly record struct CohortViewerAssignmentId(Guid Value) : IIdentifier
{
    public static CohortViewerAssignmentId New() => new(Guid.NewGuid());
    public static CohortViewerAssignmentId Empty => new(Guid.Empty);
    public bool IsEmpty => Value == Guid.Empty;
    public static implicit operator Guid(CohortViewerAssignmentId id) => id.Value;
    public static explicit operator CohortViewerAssignmentId(Guid value) => new(value);
}
