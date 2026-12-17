using AuthGate.Auth.Domain.Entities;
using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;

namespace AuthGate.Auth.Application.Common.Clients;

/// <summary>Read-only projection of an existing assignment; never grants an assignment.</summary>
public sealed class ApplicationScopeClaimPolicy
{
    private readonly Dictionary<string, string> templates;
    private ApplicationScopeClaimPolicy(string clientId, Dictionary<string, string> templates)
    {
        ClientId = clientId;
        this.templates = templates;
    }
    public string ClientId { get; }

    public static ApplicationScopeClaimPolicy? Resolve(IConfiguration configuration, string applicationCode)
    {
        var clients = ClientAuthorizationConfiguration.EnabledClients(configuration, applicationCode);
        var declarations = clients.Select(c => (Client: c, Scope: c.GetSection("Authorization:ScopeClaims")))
            .Where(x => x.Scope.Exists()).ToArray();
        string? clientId;
        IConfigurationSection section;
        if (declarations.Length != 0)
        {
            // An explicit false disables the new declaration; never fall back to a legacy grant.
            if (declarations.Any(x => !bool.TryParse(x.Scope["Enabled"], out _)))
                throw new InvalidOperationException("AUTH_SCOPE_CLAIMS_ENABLED_REQUIRED");
            var enabled = declarations.Where(x => x.Scope.GetValue<bool>("Enabled")).ToArray();
            if (enabled.Length > 1)
                throw new InvalidOperationException("AUTH_SCOPE_CLAIMS_CLIENT_AMBIGUOUS");
            if (enabled.Length == 0) return null;
            clientId = enabled[0].Client.Key;
            section = enabled[0].Scope;
        }
        else
        {
            // Legacy app-level selector retained for rolling upgrades.
            section = configuration.GetSection("ApplicationScopeClaims:Applications").GetSection(applicationCode);
            if (!section.GetValue<bool>("Enabled")) return null;
            clientId = section["AppId"];
            if (string.IsNullOrWhiteSpace(clientId) ||
                !clients.Any(c => string.Equals(c.Key, clientId, StringComparison.Ordinal))) return null;
        }
        var templates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in section.GetSection("Templates").GetChildren())
        {
            if (string.IsNullOrWhiteSpace(entry.Value)) continue;
            if (!templates.TryAdd(entry.Key, entry.Value)) return null;
        }
        return new(clientId, templates);
    }

    public string? Render(ProductScopeAssignment assignment, Guid subject, Guid organizationId)
    {
        if (!assignment.Active || subject == Guid.Empty || organizationId == Guid.Empty ||
            assignment.UserId != subject || assignment.OrganizationId != organizationId ||
            !string.Equals(assignment.AppId, ClientId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(assignment.Scope) || !templates.TryGetValue(assignment.Scope.Trim(), out var template))
            return null;
        var ids = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase)
        {
            ["organizationId"] = assignment.OrganizationId,
            ["siteId"] = assignment.SiteId,
            ["programId"] = assignment.ProgramId,
            ["cohortId"] = assignment.CohortId,
            ["examSessionId"] = assignment.ExamSessionId
        };
        var result = template;
        foreach (Match match in Regex.Matches(template, @"\{([a-zA-Z][a-zA-Z0-9]*)\}"))
        {
            if (!ids.TryGetValue(match.Groups[1].Value, out var id) || !id.HasValue || id.Value == Guid.Empty)
                return null;
            result = result.Replace(match.Value, id.Value.ToString("D"), StringComparison.Ordinal);
        }
        return string.IsNullOrWhiteSpace(result) || result.Contains('{') || result.Contains('}') ? null : result;
    }
}
