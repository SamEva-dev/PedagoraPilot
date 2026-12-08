using System.Net;
using System.Net.Http.Json;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

/// <summary>Product-side permission groups; IAM receives only explicit permission codes.</summary>
public static class GuardedAccessPermissionWriter
{
    public static bool Enabled(IConfiguration configuration) => configuration.GetValue<bool>("AuthGate:EnableGuardedPermissionWrites");
    public static bool Ready(IConfiguration configuration) => Enabled(configuration) &&
        configuration.GetValue<bool>("AuthGate:EnableGuardedRoleWrites") && configuration.GetValue<bool>("AuthGate:EnableGuardedStatusWrites");

    public static string[] Codes(string key) => key switch
    {
        "students" => [.. PedagoraPilotPermissionCodes.Learners.All],
        "sessions" => [.. PedagoraPilotPermissionCodes.Sessions.All, .. PedagoraPilotPermissionCodes.Attendance.All],
        "evaluations" => [.. PedagoraPilotPermissionCodes.Skills.All, .. PedagoraPilotPermissionCodes.Sheets.All, .. PedagoraPilotPermissionCodes.Driving.All],
        "documents" => [.. PedagoraPilotPermissionCodes.Documents.All],
        _ => []
    };

    public static bool CanWrite(OidcAccessDirectory.Directory directory, Guid organization, Guid actor, Guid target) =>
        target != Guid.Empty && actor != target && OidcAccessDirectory.CanRead(directory, organization, actor) &&
        string.Equals(directory.Actor.PrimaryRole, PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase) &&
        directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) &&
        directory.Items.Length == 1 && directory.Items[0].UserId == target && directory.Items[0].Status == "Active" &&
        directory.Items[0].MembershipStatus == "Active" && OidcAccessDirectory.IsOrdinaryRole(directory.Items[0].PrimaryRole);

    public static async Task<HttpStatusCode> WriteAsync(IHttpClientFactory clients, IConfiguration configuration,
        Guid organization, Guid actor, Guid target, string role, string group, string[] expected, bool enabled, CancellationToken ct)
    {
        var codes = Codes(group);
        if (!Ready(configuration) || codes.Length == 0 || organization == Guid.Empty || actor == Guid.Empty || target == Guid.Empty || actor == target ||
            !OidcAccessDirectory.IsOrdinaryRole(role) || expected.Any(c => !codes.Contains(c, StringComparer.OrdinalIgnoreCase))) return HttpStatusCode.Conflict;
        var key = configuration["AuthGate:InternalPermissionWriteApiKey"];
        // No fallback to a global service key, browser bearer or legacy route. Dedicated TLS authority.
        if (key is not { Length: >= 32 and <= 256 } || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !Uri.TryCreate(configuration["AuthGate:InternalPermissionWriteAuthority"], UriKind.Absolute, out var root) ||
            root.Scheme != "https" || root.AbsolutePath != "/" || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
            return HttpStatusCode.ServiceUnavailable;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(root, "/internal/application-access/permission-overrides"));
            request.Headers.Add("X-Internal-Api-Key", key);
            request.Content = JsonContent.Create(new { appId = OidcAccessDirectory.AppId, organizationId = organization,
                actorId = actor, userId = target, expectedRole = role, codes, expectedEnabled = expected, enabled });
            using var client = clients.CreateClient("AuthGateAccessDirectory");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, budget.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => HttpStatusCode.NoContent,
                HttpStatusCode.Conflict or HttpStatusCode.BadRequest => HttpStatusCode.Conflict,
                _ => HttpStatusCode.ServiceUnavailable
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        { return HttpStatusCode.ServiceUnavailable; }
    }
}
