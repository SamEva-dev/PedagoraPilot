using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Organizations;

namespace PedagoraPilot.Application.Organizations.Administration;

public sealed class OrganizationOnboardingOptions
{
    public bool RequireCompleteProfile { get; set; } = true;
    public bool RequireSiretVerification { get; set; }
    public bool RequireTrainingDeclarationVerification { get; set; }
}

public sealed record OrganizationOnboardingStatus(Guid OrganizationId, bool Ready, bool RequireCompleteProfile,
    bool RequireSiretVerification, bool RequireTrainingDeclarationVerification, IReadOnlyList<string> MissingFields,
    string SiretStatus, DateTime? SiretCheckedAtUtc, string NdaStatus, DateTime? NdaCheckedAtUtc,
    string SiretSource, string NdaSource);

public static class OrganizationOnboardingPolicy
{
    public const string ErrorKey = "ORGANIZATION_ONBOARDING_REQUIRED";
    public static OrganizationOnboardingStatus Evaluate(Organization organization, OrganizationOnboardingOptions options)
    {
        var missing = new List<string>();
        void Required(string key, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(key); }
        if (options.RequireCompleteProfile)
        {
            Required("legalName", organization.LegalName);
            Required("shortName", organization.ShortName);
            Required("country", organization.CountryCode);
            Required("address", organization.Address);
            Required("postalCode", organization.PostalCode);
            Required("city", organization.City);
            Required("email", organization.OwnerEmail);
            Required("phone", organization.OwnerPhone);
            Required("managerName", organization.ManagerName);
        }
        var requireSiret = options.RequireSiretVerification;
        var requireNda = options.RequireTrainingDeclarationVerification;
        if (requireSiret || requireNda) Required("siret", organization.Siret);
        if (requireNda) Required("trainingDeclarationNumber", organization.TrainingDeclarationNumber);
        var ready = missing.Count == 0 && (!requireSiret || (organization.SiretCheckStatus == "Verified" && organization.SiretCheckedValue == organization.Siret))
            && (!requireNda || (organization.NdaCheckStatus == "Verified" && organization.NdaCheckedValue == organization.TrainingDeclarationNumber && organization.NdaCheckedSiret == organization.Siret));
        return new(organization.Id, ready, options.RequireCompleteProfile, requireSiret, requireNda, missing,
            organization.SiretCheckStatus, organization.SiretCheckedAtUtc, organization.NdaCheckStatus,
            organization.NdaCheckedAtUtc, "Recherche d’entreprises (Sirene)", "DGEFP – Liste publique des organismes de formation");
    }
}

public interface IOrganizationRegistryVerifier
{
    Task<string> VerifySiretAsync(string siret, CancellationToken ct);
    Task<string> VerifyNdaAsync(string siret, string nda, CancellationToken ct);
}

public sealed record VerifyOrganizationRegistriesCommand(Guid OrganizationId, uint ExpectedVersion) : ICommand<OrganizationOnboardingStatus>;

public sealed class VerifyOrganizationRegistriesCommandHandler(IOrganizationRepository organizations, ICurrentUser current,
    OrganizationOnboardingOptions options, IOrganizationRegistryVerifier verifier)
    : IRequestHandler<VerifyOrganizationRegistriesCommand, OrganizationOnboardingStatus>
{
    public async Task<OrganizationOnboardingStatus> Handle(VerifyOrganizationRegistriesCommand request, CancellationToken ct)
    {
        TenantScope.Ensure(current, request.OrganizationId);
        if (current.HasContextualScopeRestrictions) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var organization = await organizations.GetByIdAsync(request.OrganizationId, true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.OrganizationNotFound);
        if (organization.Version != request.ExpectedVersion) throw new ConflictApplicationException(ErrorKeys.ConcurrencyConflict);
        var status = OrganizationOnboardingPolicy.Evaluate(organization, options);
        if (!status.RequireSiretVerification && !status.RequireTrainingDeclarationVerification) return status;
        string? siret = status.RequireSiretVerification ? await verifier.VerifySiretAsync(organization.Siret, ct) : null;
        string? nda = status.RequireTrainingDeclarationVerification ? await verifier.VerifyNdaAsync(organization.Siret, organization.TrainingDeclarationNumber, ct) : null;
        organization.RecordRegistryChecks(siret, nda);
        return OrganizationOnboardingPolicy.Evaluate(organization, options);
    }
}
