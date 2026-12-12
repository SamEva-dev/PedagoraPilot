using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Domain.Audit;

namespace PedagoraPilot.Api.Audit;
/// <summary>
/// Creates append-only audit rows. This service does not call SaveChanges:
/// the existing UnitOfWork owns the transaction.
/// </summary>
public sealed class HttpAuditWriter(IAuditEntryRepository repository, ICurrentUser currentUser, IHttpContextAccessor http, IOrganizationMemberRepository members) : IAuditWriter
{
    public async Task WriteAsync(string action, string entityType, string? entityId = null, string? beforeJson = null, string? afterJson = null, string? metadataJson = null, CancellationToken cancellationToken = default)
    {
        var ctx = http.HttpContext;
        var activity = Activity.Current;
        var displayName = currentUser.DisplayName;
        if (AuditBusinessEvent.MissingName(displayName) && currentUser.OrganizationId is Guid org && currentUser.UserId is Guid user)
        {
            var member = await members.GetByAuthGateUserAsync(org, user, false, cancellationToken);
            if (member is not null) displayName = $"{member.FirstName} {member.LastName}".Trim();
        }
        if (AuditBusinessEvent.MissingName(displayName)) displayName = null;
        var entry = AuditEntry.Create(currentUser.OrganizationId, currentUser.UserId, displayName, action, entityType, entityId, ctx?.Request.Path.Value, ctx?.TraceIdentifier, activity?.TraceId.ToString(), ctx?.Connection.RemoteIpAddress?.ToString(), beforeJson, afterJson, metadataJson);
        await repository.AddAsync(entry, cancellationToken);
    }
}
