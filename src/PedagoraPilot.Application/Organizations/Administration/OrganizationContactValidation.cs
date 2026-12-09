using PedagoraPilot.Application.Common.Errors;

namespace PedagoraPilot.Application.Organizations.Administration;

internal static class OrganizationContactValidation
{
    public static void Validate(string? country, string? postalCode, string? website)
    {
        var postal = postalCode?.Trim() ?? string.Empty;
        var url = website?.Trim() ?? string.Empty;
        // Postal formats differ across countries. Only constrain the French format here.
        if ((string.IsNullOrWhiteSpace(country) || country.Trim().Equals("FR", StringComparison.OrdinalIgnoreCase))
            && postal.Length > 0 && (postal.Length != 5 || postal.Any(c => c < '0' || c > '9')))
            throw new ValidationApplicationException("ORGANIZATION_POSTAL_CODE_INVALID");
        if (url.Length > 0 && (url.Any(char.IsWhiteSpace) || url.Contains('\\') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.HostNameType != UriHostNameType.Dns || !uri.IdnHost.TrimEnd('.').Contains('.') ||
            uri.UserInfo.Length > 0))
            throw new ValidationApplicationException("ORGANIZATION_WEBSITE_INVALID");
    }
}
