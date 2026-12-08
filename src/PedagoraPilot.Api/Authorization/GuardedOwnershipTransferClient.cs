using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

public enum OwnershipTransferRemoteOutcome { NotSent, ReceiptVerified, Pending, ReviewRequired, CancellationVerified }
public sealed record OwnershipTransferRemoteResult(OwnershipTransferRemoteOutcome Outcome, OwnershipTransferReceipt? Receipt = null, OwnershipTransferCancellation? Cancellation = null);

/// <summary>
/// B4B transport adapter. Deliberately not connected to any controller or hosted service in C1.
/// An authenticated, persisted and exclusively reserved intent is a prerequisite for its future caller.
/// A non-200 response is never proof that a previous attempt did not commit.
/// </summary>
public static class GuardedOwnershipTransferClient
{
    public static bool Ready(IConfiguration configuration) =>
        configuration.GetValue<bool>("AuthGate:EnableGuardedOwnershipTransfers") && GuardedAccessPermissionWriter.Ready(configuration) &&
        configuration.GetValue<bool>("OidcApi:Enabled") && configuration.GetValue<bool>("OidcApi:BusinessEnforcementEnabled");

    public static bool TransportConfigured(IConfiguration configuration) =>
        configuration["AuthGate:InternalPermissionWriteApiKey"] is { Length: >= 32 and <= 256 } key &&
        !key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        Uri.TryCreate(configuration["AuthGate:InternalPermissionWriteAuthority"], UriKind.Absolute, out var root) &&
        root.Scheme == "https" && root.AbsolutePath == "/" && root.UserInfo.Length == 0 && root.Query.Length == 0 && root.Fragment.Length == 0;

    public static bool HasCanonicalBinding(OwnershipTransferIntent intent) =>
        intent.AppId == OidcAccessDirectory.AppId &&
        intent.ExpectedOwnerRole == PedagoraPilotRoleCodes.OrganizationAdministrator &&
        intent.PreviousOwnerRole == PedagoraPilotRoleCodes.OrganizationDirection &&
        OwnershipTransferPreflight.IsCandidateRole(intent.ExpectedTargetRole) &&
        PedagoraPilotRoleCodes.All.Contains(intent.ExpectedTargetRole, StringComparer.Ordinal);

    public static async Task<OwnershipTransferRemoteResult> SendAsync(IHttpClientFactory clients, IConfiguration configuration,
        OwnershipTransferIntent intent, CancellationToken ct)
        => await SendCoreAsync(clients, configuration, intent, false, ct);

    private static async Task<OwnershipTransferRemoteResult> SendCoreAsync(IHttpClientFactory clients, IConfiguration configuration,
        OwnershipTransferIntent intent, bool cancel, CancellationToken ct)
    {
        if (!Ready(configuration) || intent.State != OwnershipTransferState.Reserved || !HasCanonicalBinding(intent))
            return new(OwnershipTransferRemoteOutcome.NotSent);
        var key = configuration["AuthGate:InternalPermissionWriteApiKey"];
        if (key is not { Length: >= 32 and <= 256 } || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !Uri.TryCreate(configuration["AuthGate:InternalPermissionWriteAuthority"], UriKind.Absolute, out var root) ||
            root.Scheme != "https" || root.AbsolutePath != "/" || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
            return new(OwnershipTransferRemoteOutcome.NotSent);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "/internal/application-access/ownership-transfers" + (cancel ? "/cancel" : "")));
            request.Headers.Add("X-Internal-Api-Key", key);
            request.Content = JsonContent.Create(new
            {
                operationId = intent.Id.Value, appId = intent.AppId, organizationId = intent.OrganizationId,
                actorId = intent.ActorId, targetId = intent.TargetId, expectedOwnerRole = intent.ExpectedOwnerRole,
                expectedTargetRole = intent.ExpectedTargetRole, previousOwnerRole = intent.PreviousOwnerRole
            });
            // Existing registration disables redirects and cookies. Never forward a user token.
            using var client = clients.CreateClient("AuthGateAccessDirectory");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, budget.Token);
            // Only a conflict triggers a terminal arbitration; a timeout or credential failure never does.
            if (!cancel && response.StatusCode == HttpStatusCode.Conflict)
                return await SendCoreAsync(clients, configuration, intent, true, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return new(response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                    ? OwnershipTransferRemoteOutcome.ReviewRequired : OwnershipTransferRemoteOutcome.Pending);
            var json = await response.Content.ReadAsStringAsync(budget.Token);
            var cancellation = ReadCancellation(json);
            if (intent.MatchesCancellation(cancellation)) return new(OwnershipTransferRemoteOutcome.CancellationVerified, Cancellation: cancellation);
            var receipt = ReadReceipt(json);
            return intent.MatchesReceipt(receipt)
                ? new(OwnershipTransferRemoteOutcome.ReceiptVerified, receipt)
                : new(OwnershipTransferRemoteOutcome.ReviewRequired);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        {
            return new(OwnershipTransferRemoteOutcome.Pending);
        }
    }

    private static OwnershipTransferCancellation? ReadCancellation(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.EnumerateObject().Any(p => !names.Add(p.Name)) || names.Contains("committedAtUtc")) return null;
            return new(root.GetProperty("operationId").GetGuid(), root.GetProperty("appId").GetString() ?? "",
                root.GetProperty("organizationId").GetGuid(), root.GetProperty("actorId").GetGuid(), root.GetProperty("targetId").GetGuid(),
                root.GetProperty("expectedOwnerRole").GetString() ?? "", root.GetProperty("expectedTargetRole").GetString() ?? "",
                root.GetProperty("previousOwnerRole").GetString() ?? "", root.GetProperty("cancelledAtUtc").GetDateTimeOffset(),
                root.GetProperty("state").GetString() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    private static OwnershipTransferReceipt? ReadReceipt(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // Reject duplicate fields (including alternate casing), not silently last-wins JSON.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.EnumerateObject().Any(p => !names.Add(p.Name)) || names.Contains("cancelledAtUtc")) return null;
            return new OwnershipTransferReceipt(root.GetProperty("operationId").GetGuid(),
                root.GetProperty("appId").GetString() ?? "", root.GetProperty("organizationId").GetGuid(),
                root.GetProperty("previousOwnerUserId").GetGuid(), root.GetProperty("newOwnerUserId").GetGuid(),
                root.GetProperty("previousOwnerRole").GetString() ?? "", root.GetProperty("newOwnerRole").GetString() ?? "",
                root.GetProperty("committedAtUtc").GetDateTimeOffset(), root.GetProperty("state").GetString() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        { return null; }
    }
}
