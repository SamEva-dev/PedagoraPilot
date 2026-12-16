using PedagoraPilot.Domain.Access;

namespace PedagoraPilot.Application.Access.Members;

/// <summary>Local product membership state for display only. Not an authentication or authorization decision.</summary>
public static class OrganizationAccessDisplay
{
    public static string FromMember(OrganizationMember? member)
    {
        if (member is null) return "unknown";
        if (member.AccessLifecycleState == "Revoked") return "revoked";
        if (member.AccessLifecycleState == "Suspended") return "suspended";
        if (member.PendingRoleChangeTo is not null || member.AccessLifecycleState is not (null or "Active"))
            return "transition";
        return member.IsActive ? "active" : "inactive";
    }
}
