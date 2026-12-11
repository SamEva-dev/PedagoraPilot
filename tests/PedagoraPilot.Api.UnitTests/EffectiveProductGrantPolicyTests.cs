using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class EffectiveProductGrantPolicyTests
{
    [Fact]
    public void Viewer_cannot_gain_write_from_explicit_override()
    {
        string view = PedagoraPilotPermissionCodes.Sessions.View;
        string write = PedagoraPilotPermissionCodes.Sessions.Manage;
        Assert.Equal(new[] { view }, EffectiveProductGrantPolicy.Resolve(
            [PedagoraPilotRoleCodes.ReadOnly], [view, write], [write]));
    }
    [Fact]
    public void No_grants_are_manufactured_and_scope_is_separate()
    {
        Assert.Empty(EffectiveProductGrantPolicy.Resolve([PedagoraPilotRoleCodes.ReadOnly],
            ["pedagora.scope.organization"], [PedagoraPilotPermissionCodes.Sessions.View]));
    }
    [Fact]
    public void Other_roles_keep_explicit_grants_and_mixed_roles_are_not_viewer_only()
    {
        string write = PedagoraPilotPermissionCodes.Sessions.Manage;
        Assert.Equal(new[] { write }, EffectiveProductGrantPolicy.Resolve(
            [PedagoraPilotRoleCodes.Student], [write], [write]));
        Assert.False(EffectiveProductGrantPolicy.IsReadOnlyOnly([PedagoraPilotRoleCodes.ReadOnly, PedagoraPilotRoleCodes.Trainer]));
    }
}
