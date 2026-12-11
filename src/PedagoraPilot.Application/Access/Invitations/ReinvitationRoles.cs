using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Access.Invitations;

/// <summary>Same ordinary roles as the guarded status workflow; owner/direction/tutor flows remain separate.</summary>
public static class ReinvitationRoles
{
    public static bool IsOrdinary(string role) => new[]
    {
        PedagoraPilotRoleCodes.Trainer, PedagoraPilotRoleCodes.PedagogicalManager,
        PedagoraPilotRoleCodes.Student, PedagoraPilotRoleCodes.Jury,
        PedagoraPilotRoleCodes.Secretariat, PedagoraPilotRoleCodes.ReadOnly
    }.Contains(role, StringComparer.OrdinalIgnoreCase);
}
