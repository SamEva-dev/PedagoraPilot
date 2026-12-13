using DomainRelay.Abstractions;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Contracts.Administration;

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
    // A profile may be saved incrementally until it first satisfies all identity fields.
    // Registry verification is independent: an identifier change can require re-verification.
    public static bool HasCompleteProfile(Organization organization) =>
        ProfileFields(organization).All(field => !string.IsNullOrWhiteSpace(field.Value));

    private static (string Key, string? Value)[] ProfileFields(Organization organization) =>
    [
        ("legalName", organization.LegalName), ("shortName", organization.ShortName),
        ("country", organization.CountryCode), ("address", organization.Address),
        ("postalCode", organization.PostalCode), ("city", organization.City),
        ("email", organization.OwnerEmail), ("phone", organization.OwnerPhone),
        ("managerName", organization.ManagerName)
    ];

    public static void ValidateProfileUpdate(Organization organization, UpdateOrganizationAdministrationRequest request,
        OrganizationOnboardingOptions options)
    {
        static void Required(string? value, string error)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ValidationApplicationException(error);
        }
        Required(request.LegalName, "ORGANIZATION_LEGAL_NAME_REQUIRED");
        if (!options.RequireCompleteProfile) return;
        // These two fields have domain defaults; reject explicit blanks rather than silently replacing them.
        Required(request.ShortName, "ORGANIZATION_SHORT_NAME_REQUIRED");
        Required(request.Country, "ORGANIZATION_COUNTRY_REQUIRED");
        if (!HasCompleteProfile(organization)) return;
        Required(request.Address, "ORGANIZATION_ADDRESS_REQUIRED");
        Required(request.PostalCode, "ORGANIZATION_POSTAL_CODE_REQUIRED");
        Required(request.City, "ORGANIZATION_CITY_REQUIRED");
        Required(request.Email, "ORGANIZATION_EMAIL_REQUIRED");
        Required(request.Phone, "ORGANIZATION_PHONE_REQUIRED");
        Required(request.ManagerName, "ORGANIZATION_MANAGER_REQUIRED");
    }

    public static OrganizationOnboardingStatus Evaluate(Organization organization, OrganizationOnboardingOptions options)
    {
        var missing = new List<string>();
        void Required(string key, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(key); }
        if (options.RequireCompleteProfile)
        {
            foreach (var field in ProfileFields(organization)) Required(field.Key, field.Value);
        }
        var requireSiret = options.RequireSiretVerification;
        var requireNda = options.RequireTrainingDeclarationVerification;
        if (requireSiret || requireNda) Required("siret", organization.Siret);
        if (requireNda) Required("trainingDeclarationNumber", organization.TrainingDeclarationNumber);
        var ready = missing.Count == 0 && (!requireSiret || (organization.SiretCheckStatus == "Verified" && organization.SiretCheckedValue == organization.Siret))
            && (!requireNda || (organization.NdaCheckStatus == "Verified" && organization.NdaCheckedValue == organization.TrainingDeclarationNumber && organization.NdaCheckedSiret == organization.Siret));
        return new(organization.Id, ready, options.RequireCompleteProfile, requireSiret, requireNda, missing,
            string.IsNullOrWhiteSpace(organization.Siret) ? "Missing" : organization.SiretCheckStatus, string.IsNullOrWhiteSpace(organization.Siret) ? null : organization.SiretCheckedAtUtc,
            string.IsNullOrWhiteSpace(organization.TrainingDeclarationNumber) ? "Missing" : organization.NdaCheckStatus, string.IsNullOrWhiteSpace(organization.TrainingDeclarationNumber) ? null : organization.NdaCheckedAtUtc, "Recherche d’entreprises (Sirene)", "DGEFP – Liste publique des organismes de formation");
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
        // Do not call external registries or persist a negative result for missing identifiers.
        if ((status.RequireSiretVerification || status.RequireTrainingDeclarationVerification) && string.IsNullOrWhiteSpace(organization.Siret))
            throw new ValidationApplicationException("ORGANIZATION_SIRET_REQUIRED");
        if (status.RequireTrainingDeclarationVerification && string.IsNullOrWhiteSpace(organization.TrainingDeclarationNumber))
            throw new ValidationApplicationException("ORGANIZATION_NDA_REQUIRED");
        OrganizationContactValidation.Validate(organization.CountryCode, null, null, null, null, organization.Siret,
            status.RequireTrainingDeclarationVerification ? organization.TrainingDeclarationNumber : null);
        string? siret = status.RequireSiretVerification ? await verifier.VerifySiretAsync(organization.Siret, ct) : null;
        string? nda = status.RequireTrainingDeclarationVerification ? await verifier.VerifyNdaAsync(organization.Siret, organization.TrainingDeclarationNumber, ct) : null;
        organization.RecordRegistryChecks(siret, nda);
        return OrganizationOnboardingPolicy.Evaluate(organization, options);
    }
}
