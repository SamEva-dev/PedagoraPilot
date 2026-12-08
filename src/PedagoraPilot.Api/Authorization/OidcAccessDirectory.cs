using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Itech.Security.AuthGate;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

/// <summary>Product-side adapter for the generic internal IAM directory. No browser bearer,
/// header, URL or unverified tenant is forwarded to the identity provider.</summary>
public static class OidcAccessDirectory
{
    public const string AppId = "pedagora-pilot-web";
    public const string ApplicationCode = "pedagora-pilot";

    public sealed record Identity(Guid UserId, Guid OrganizationId, string Email, string FirstName,
        string LastName, string Status, string PrimaryRole, string[] Permissions, bool RoleWriteReady = false, string? MembershipStatus = null, bool StatusWriteReady = false);
    public sealed record Directory(string AppId, string ApplicationCode, Guid OrganizationId,
        Identity Actor, Identity[] Items, string[] RolesAvailable, int TotalCount, int Page, int PageSize, bool GuardedRoleWrites = false, bool GuardedStatusWrites = false);

    public static bool IsManager(IEnumerable<string> roles) => roles.Any(r =>
        string.Equals(r, PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(r, PedagoraPilotRoleCodes.OrganizationDirection, StringComparison.OrdinalIgnoreCase));

    public static bool CanRead(Directory result, Guid organization, Guid actor) =>
        HasValidBinding(result, organization, actor, result.Page, result.PageSize) &&
        result.Actor.Status == "Active" && IsManager([result.Actor.PrimaryRole]) &&
        result.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.Manage, StringComparer.OrdinalIgnoreCase);

    public static bool HasValidBinding(Directory result, Guid organization, Guid actor, int page, int pageSize)
    {
        if (organization == Guid.Empty || actor == Guid.Empty || result.AppId != AppId ||
            result.ApplicationCode != ApplicationCode || result.OrganizationId != organization ||
            result.Page != page || result.PageSize != pageSize || page < 1 || pageSize is < 1 or > 100 ||
            result.TotalCount < 0 || result.Actor is null || result.Actor.UserId != actor ||
            !ValidIdentity(result.Actor, organization) || result.Items is null || result.RolesAvailable is null ||
            result.Items.Length > pageSize || result.Items.Length > result.TotalCount ||
            result.RolesAvailable.Any(string.IsNullOrWhiteSpace)) return false;
        return result.Items.All(x => ValidIdentity(x, organization)) &&
            result.Items.Select(x => x.UserId).Distinct().Count() == result.Items.Length;
    }

    private static bool ValidIdentity(Identity? identity, Guid organization) => identity is not null &&
        identity.UserId != Guid.Empty && identity.OrganizationId == organization &&
        identity.Status is "Active" or "Suspended" && identity.Email is not null && identity.FirstName is not null &&
        identity.LastName is not null && identity.PrimaryRole is not null && identity.Permissions is not null &&
        identity.Permissions.All(x => !string.IsNullOrWhiteSpace(x));

    public static bool TryReadPage(IQueryCollection query, out int page, out int pageSize, out string search)
    {
        page = 1; pageSize = 100; search = string.Empty;
        if (query.TryGetValue("page", out var p) && (p.Count != 1 || !int.TryParse(p[0], out page))) return false;
        if (query.TryGetValue("pageSize", out var s) && (s.Count != 1 || !int.TryParse(s[0], out pageSize))) return false;
        if (query.TryGetValue("search", out var q))
        {
            if (q.Count != 1) return false;
            search = (q[0] ?? string.Empty).Trim();
        }
        return page >= 1 && pageSize is >= 1 and <= 100 && page <= int.MaxValue / pageSize && search.Length <= 100;
    }

    public static async Task<Directory?> ReadAsync(IHttpClientFactory clients, IConfiguration configuration,
        AuthGateServiceClient sharedClient, Guid organization, Guid actor, int page, int pageSize, string search, CancellationToken ct, bool includeRevoked = false)
    {
        if (organization == Guid.Empty || actor == Guid.Empty || page < 1 || pageSize is < 1 or > 100 ||
            page > int.MaxValue / pageSize || search.Length > 100) return null;
        var key = configuration["AuthGate:InternalApplicationAccessApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return null;
        var query = $"?appId={AppId}&organizationId={organization:D}&includeAuthorization=true&actorId={actor:D}" +
                    $"&page={page}&pageSize={pageSize}&search={Uri.EscapeDataString(search)}" +
                    (includeRevoked ? "&includeRevoked=true" : "");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = configuration.GetValue<bool>("AuthGate:UseSharedInternalAccess")
                ? await ReadSharedAsync(configuration, sharedClient, key, query, budget.Token)
                : await ReadLegacyAsync(clients, configuration, key, query, budget.Token);
            // An upstream credential error is not evidence that the browser session expired.
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is > 1024 * 1024 ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return null;
            var directory = await response.Content.ReadFromJsonAsync<Directory>(cancellationToken: budget.Token);
            return directory is not null && HasValidBinding(directory, organization, actor, page, pageSize) ? directory : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static Task<HttpResponseMessage> ReadSharedAsync(IConfiguration config, AuthGateServiceClient client,
        string key, string query, CancellationToken ct)
    {
        if (!Uri.TryCreate(config["AuthGate:InternalAccessAuthority"], UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Invalid internal authority.");
        // Reuse the already supported generic `users` operation (no package changes).
        return client.SendInternalKeyAsync(uri, "users", key, HttpMethod.Get, query: query, cancellationToken: ct);
    }

    private static async Task<HttpResponseMessage> ReadLegacyAsync(IHttpClientFactory clients, IConfiguration config,
        string key, string query, CancellationToken ct)
    {
        if (!Uri.TryCreate(config["AuthGate:BaseUrl"], UriKind.Absolute, out var root) ||
            root.Scheme is not ("http" or "https") || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid internal authority.");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(root.ToString().TrimEnd('/') + "/internal/application-access/users" + query));
        request.Headers.Add("X-Internal-Api-Key", key);
        using var client = clients.CreateClient("AuthGateAccessDirectory");
        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    public static bool IsOrdinaryRole(string role) => new[]
    {
        PedagoraPilotRoleCodes.Trainer, PedagoraPilotRoleCodes.PedagogicalManager,
        PedagoraPilotRoleCodes.Student, PedagoraPilotRoleCodes.Jury,
        PedagoraPilotRoleCodes.Secretariat, PedagoraPilotRoleCodes.ReadOnly
    }.Contains(role, StringComparer.OrdinalIgnoreCase);

    public static bool CanWriteRole(Directory directory, Guid organization, Guid actor, Guid target) =>
        actor != target && target != Guid.Empty && directory.GuardedRoleWrites && CanRead(directory, organization, actor) &&
        string.Equals(directory.Actor.PrimaryRole, PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase) &&
        directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) &&
        directory.Items.Length == 1 && directory.Items[0].UserId == target && directory.Items[0].Status == "Active" &&
        directory.Items[0].RoleWriteReady && IsOrdinaryRole(directory.Items[0].PrimaryRole);

    public static async Task<HttpStatusCode> WriteRoleAsync(IHttpClientFactory clients, IConfiguration config,
        AuthGateServiceClient sharedClient, Guid organization, Guid target, string from, string to, CancellationToken ct)
    {
        if (organization == Guid.Empty || target == Guid.Empty || !IsOrdinaryRole(from) || !IsOrdinaryRole(to) ||
            string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return HttpStatusCode.Conflict;
        var key = config["AuthGate:InternalApplicationAccessApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return HttpStatusCode.ServiceUnavailable;
        var payload = new { appId = AppId, organizationId = organization, userId = target, role = to, expectedRole = from };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            HttpResponseMessage response;
            if (config.GetValue<bool>("AuthGate:UseSharedInternalAccess"))
            {
                if (!Uri.TryCreate(config["AuthGate:InternalAccessAuthority"], UriKind.Absolute, out var root))
                    return HttpStatusCode.ServiceUnavailable;
                response = await sharedClient.SendInternalKeyAsync(root, "role", key, HttpMethod.Put, payload, cancellationToken: budget.Token);
            }
            else
            {
                if (!Uri.TryCreate(config["AuthGate:BaseUrl"], UriKind.Absolute, out var root) ||
                    root.Scheme is not ("http" or "https") || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
                    return HttpStatusCode.ServiceUnavailable;
                using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(root.ToString().TrimEnd('/') + "/internal/application-access/role"));
                request.Headers.Add("X-Internal-Api-Key", key);
                request.Content = JsonContent.Create(payload);
                using var client = clients.CreateClient("AuthGateAccessDirectory");
                response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, budget.Token);
            }
            using (response)
            {
                return response.StatusCode switch
                {
                    HttpStatusCode.NoContent => HttpStatusCode.NoContent,
                    HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.NotFound => HttpStatusCode.Conflict,
                    _ => HttpStatusCode.ServiceUnavailable
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        { return HttpStatusCode.ServiceUnavailable; }
    }

    public static bool CanWriteStatus(Directory directory, Guid organization, Guid actor, Guid target) =>
        actor != target && target != Guid.Empty && directory.GuardedStatusWrites && CanRead(directory, organization, actor) &&
        string.Equals(directory.Actor.PrimaryRole, PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase) &&
        directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) &&
        directory.Items.Length == 1 && directory.Items[0].UserId == target && directory.Items[0].StatusWriteReady &&
        IsOrdinaryRole(directory.Items[0].PrimaryRole) && (directory.Items[0].MembershipStatus is "Active" or "Suspended" or "Revoked");

    public static async Task<HttpStatusCode> WriteStatusAsync(IHttpClientFactory clients, IConfiguration config,
        AuthGateServiceClient sharedClient, Guid organization, Guid target, string primary, string from, string to, CancellationToken ct)
    {
        if (organization == Guid.Empty || target == Guid.Empty || !IsOrdinaryRole(primary) ||
            (from, to) is not (("Active", "Suspended") or ("Suspended", "Active") or ("Active", "Revoked") or ("Suspended", "Revoked"))) return HttpStatusCode.Conflict;
        var key = config["AuthGate:InternalApplicationAccessApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return HttpStatusCode.ServiceUnavailable;
        var payload = new { appId = AppId, organizationId = organization, userId = target, status = to, expectedStatus = from, expectedRole = primary };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            HttpResponseMessage response;
            if (config.GetValue<bool>("AuthGate:UseSharedInternalAccess"))
            {
                if (!Uri.TryCreate(config["AuthGate:InternalAccessAuthority"], UriKind.Absolute, out var root))
                    return HttpStatusCode.ServiceUnavailable;
                response = await sharedClient.SendInternalKeyAsync(root, "membership-status", key, HttpMethod.Put, payload, cancellationToken: budget.Token);
            }
            else
            {
                if (!Uri.TryCreate(config["AuthGate:BaseUrl"], UriKind.Absolute, out var root) ||
                    root.Scheme is not ("http" or "https") || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
                    return HttpStatusCode.ServiceUnavailable;
                using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(root.ToString().TrimEnd('/') + "/internal/application-access/membership-status"));
                request.Headers.Add("X-Internal-Api-Key", key);
                request.Content = JsonContent.Create(payload);
                using var client = clients.CreateClient("AuthGateAccessDirectory");
                response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, budget.Token);
            }
            using (response)
            {
                return response.StatusCode switch
                {
                    HttpStatusCode.NoContent => HttpStatusCode.NoContent,
                    HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.NotFound => HttpStatusCode.Conflict,
                    _ => HttpStatusCode.ServiceUnavailable
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        { return HttpStatusCode.ServiceUnavailable; }
    }

    // Product presentation mapping belongs in PedagoraPilot, not in AuthGate.
    public sealed record PermissionGroup(string Key, bool Enabled);
    public static PermissionGroup[] GroupPermissions(IEnumerable<string> permissions)
    {
        var granted = permissions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Groups.Select(x => new PermissionGroup(x.Key, x.Value.Any(granted.Contains))).ToArray();
    }

    private static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["students"] = PedagoraPilotPermissionCodes.Learners.All,
        ["sessions"] = [.. PedagoraPilotPermissionCodes.Sessions.All, .. PedagoraPilotPermissionCodes.Attendance.All],
        ["evaluations"] = [.. PedagoraPilotPermissionCodes.Skills.All, .. PedagoraPilotPermissionCodes.Sheets.All, .. PedagoraPilotPermissionCodes.Driving.All],
        ["documents"] = PedagoraPilotPermissionCodes.Documents.All,
        ["certification"] = [.. PedagoraPilotPermissionCodes.Certification.All, .. PedagoraPilotPermissionCodes.Jury.All, .. PedagoraPilotPermissionCodes.Results.All],
        ["reports"] = [PedagoraPilotPermissionCodes.Statistics.View, .. PedagoraPilotPermissionCodes.Reports.All, .. PedagoraPilotPermissionCodes.Audit.All],
        ["administration"] = [PedagoraPilotPermissionCodes.Organization.Manage, PedagoraPilotPermissionCodes.Access.Manage,
            PedagoraPilotPermissionCodes.Sites.Manage, PedagoraPilotPermissionCodes.Programs.Manage,
            PedagoraPilotPermissionCodes.Referentials.Manage, PedagoraPilotPermissionCodes.Cohorts.Manage]
    };
}
