using PedagoraPilot.Application.Common.Errors;

namespace PedagoraPilot.Application.Organizations.Administration;

internal static class OrganizationContactValidation
{
    private static readonly HashSet<string> Countries = new("AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP KE KG KH KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW MX MY MZ NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY QA RE RO RS RU RW SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ UA UG UM US UY UZ VA VC VE VG VI VN VU WF WS YE YT ZA ZM ZW".Split(' '), StringComparer.Ordinal);
    public static void Validate(string? country, string? postalCode, string? website, string? email, string? phone, string? siret, string? nda)
    {
        static string Clean(string? value) => value?.Trim() ?? string.Empty;
        static bool Match(string value, string pattern) => System.Text.RegularExpressions.Regex.IsMatch(value, pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var iso = Clean(country).ToUpperInvariant();
        if (iso.Length > 0 && !Countries.Contains(iso)) throw new ValidationApplicationException("ORGANIZATION_COUNTRY_CODE_INVALID");
        var mail = Clean(email);
        if (mail.Length > 0 && !Match(mail, @"^[^\s@]+@[^\s@]+\.[^\s@]+$")) throw new ValidationApplicationException("ORGANIZATION_EMAIL_INVALID");
        var tel = Clean(phone);
        var digits = tel.Count(c => c >= '0' && c <= '9');
        if (tel.Length > 0 && (!Match(tel, @"^\+?[0-9 ().-]+$") || digits < 7 || digits > 15 || ((iso == "FR" || iso.Length == 0) && !tel.StartsWith('+') && !tel.StartsWith("00") && digits != 10)))
            throw new ValidationApplicationException("ORGANIZATION_PHONE_INVALID");
        var registration = Clean(siret);
        if (registration.Length > 0 && !Match(registration, @"^[0-9]{14}$")) throw new ValidationApplicationException("ORGANIZATION_SIRET_INVALID");
        var declaration = Clean(nda).ToUpperInvariant();
        if (declaration.Length > 0 && !Match(declaration, @"^[A-Z0-9]{11}$")) throw new ValidationApplicationException("ORGANIZATION_NDA_INVALID");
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
