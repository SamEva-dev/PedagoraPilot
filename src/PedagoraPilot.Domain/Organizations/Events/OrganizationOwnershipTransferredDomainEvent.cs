using PedagoraPilot.Domain.Common;

namespace PedagoraPilot.Domain.Organizations.Events;

public sealed record OrganizationOwnershipTransferredDomainEvent(Guid OrganizationId, Guid PreviousOwnerUserId, Guid NewOwnerUserId) : DomainEvent;
