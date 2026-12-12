using Microsoft.Extensions.Configuration;

namespace PedagoraPilot.Infrastructure.Reporting;

public sealed record AuditRetentionPolicy(bool Enabled, bool DryRun, int Days, Guid[] Organizations)
{
    public static AuditRetentionPolicy Read(IConfiguration configuration)
    {
        var enabled = configuration.GetValue("Reporting:AuditRetention:Enabled", false);
        var dryRun = configuration.GetValue("Reporting:AuditRetention:DryRun", true);
        if (!enabled) return new(false, true, 0, []);
        var days = configuration.GetValue("Reporting:AuditRetentionDays", 3650);
        if (days < 1 || days > 36500) throw new InvalidOperationException("Invalid audit retention duration.");
        var approved = configuration.GetSection("Reporting:AuditRetention:ApprovedOrganizations").Get<Guid[]>() ?? [];
        var held = configuration.GetSection("Reporting:AuditRetention:LegalHoldOrganizations").Get<Guid[]>() ?? [];
        if (approved.Length > 100 || approved.Contains(Guid.Empty) || held.Contains(Guid.Empty))
            throw new InvalidOperationException("Invalid audit retention organization list.");
        return new(true, dryRun, days, approved.Distinct().Except(held).ToArray());
    }
}
