namespace PedagoraPilot.Contracts.Reporting;

// Optional filters shared by the activity and changes views. Dates are inclusive UTC instants.
public sealed record AuditFilterDto(string? Search = null, string? Category = null,
    string? EntityId = null, bool ChangesOnly = false)
{
    // Internal export mode; never bound directly from a client filter.
    public bool ExportSnapshot { get; init; }
}
