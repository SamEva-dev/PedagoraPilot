using System.Text.Json;
using PedagoraPilot.Application.Organizations.Administration;

namespace PedagoraPilot.Api.Services;

public sealed class OrganizationRegistryVerifier(HttpClient client) : IOrganizationRegistryVerifier
{
    private static bool Digits(string value, int length) => value.Length == length && value.All(c => c is >= '0' and <= '9');
    private static string? Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool ActiveEstablishment(JsonElement item, string siret) => Text(item, "siret") == siret && Text(item, "etat_administratif") == "A";

    public Task<string> VerifySiretAsync(string siret, CancellationToken ct)
    {
        if (!Digits(siret, 14)) return Task.FromResult("Invalid");
        return CheckAsync("https://recherche-entreprises.api.gouv.fr/search?q=" + siret, root =>
        {
            foreach (var company in root.GetProperty("results").EnumerateArray())
            {
                if (Text(company, "siren") != siret[..9] || Text(company, "etat_administratif") != "A") continue;
                if (company.TryGetProperty("siege", out var seat) && ActiveEstablishment(seat, siret)) return true;
                if (company.TryGetProperty("matching_etablissements", out var matches) && matches.ValueKind == JsonValueKind.Array && matches.EnumerateArray().Any(item => ActiveEstablishment(item, siret))) return true;
            }
            return false;
        }, ct);
    }

    public Task<string> VerifyNdaAsync(string siret, string nda, CancellationToken ct)
    {
        nda = nda.Trim().ToUpperInvariant();
        if (!Digits(siret, 14) || nda.Length != 11 || !nda.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z')) return Task.FromResult("Invalid");
        var siren = siret[..9];
        var where = Uri.EscapeDataString($"numerodeclarationactivite = '{nda}' AND siren = '{siren}'");
        return CheckAsync("https://dgefp.opendatasoft.com/api/explore/v2.1/catalog/datasets/liste-publique-des-of-v2/records?limit=10&where=" + where,
            root => root.GetProperty("results").EnumerateArray().Any(item => Text(item, "numerodeclarationactivite") == nda && Text(item, "siren") == siren), ct);
    }

    private async Task<string> CheckAsync(string url, Func<JsonElement, bool> matches, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return "Unavailable";
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return matches(json.RootElement) ? "Verified" : "Invalid";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "Unavailable"; }
        catch (HttpRequestException) { return "Unavailable"; }
        catch (IOException) { return "Unavailable"; }
        catch (JsonException) { return "Unavailable"; }
        catch (InvalidOperationException) { return "Unavailable"; }
        catch (KeyNotFoundException) { return "Unavailable"; }
    }
}
