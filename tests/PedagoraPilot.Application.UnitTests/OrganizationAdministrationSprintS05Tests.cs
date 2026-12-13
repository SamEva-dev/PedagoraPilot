using FluentAssertions;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Organizations.Administration;
using PedagoraPilot.Contracts.Administration;
using PedagoraPilot.Domain.Organizations;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class OrganizationAdministrationSprintS05Tests
{
    [Fact]
    public async Task Update_requires_explicit_version_and_rejects_stale_write()
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), new OrganizationOnboardingOptions());
        var before = org.Version;

        var missing = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(null)), CancellationToken.None);
        (await missing.Should().ThrowAsync<ConflictApplicationException>()).Which.ErrorKey.Should().Be(ErrorKeys.ConcurrencyConflict);
        org.Version.Should().Be(before);

        var saved = await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(before)), CancellationToken.None);
        saved.Version.Should().Be(before + 1);
        org.Version.Should().Be(before + 1);

        var stale = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(before)), CancellationToken.None);
        (await stale.Should().ThrowAsync<ConflictApplicationException>()).Which.ErrorKey.Should().Be(ErrorKeys.ConcurrencyConflict);
        org.Version.Should().Be(before + 1);
    }

    [Fact]
    public async Task Update_rejects_cross_tenant_request()
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(Guid.NewGuid()), new OrganizationOnboardingOptions());
        var action = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(org.Version)), CancellationToken.None);
        await action.Should().ThrowAsync<ForbiddenApplicationException>();
    }

    [Theory]
    [InlineData("FR", "ABC", "", "ORGANIZATION_POSTAL_CODE_INVALID")]
    [InlineData("FR", "0600", "", "ORGANIZATION_POSTAL_CODE_INVALID")]
    [InlineData("FR", "06000", "https://invalid", "ORGANIZATION_WEBSITE_INVALID")]
    [InlineData("FR", "06000", "javascript:alert(1)", "ORGANIZATION_WEBSITE_INVALID")]
    [InlineData("FR", "06000", "https://user@example.com", "ORGANIZATION_WEBSITE_INVALID")]
    public async Task Invalid_contact_fields_are_rejected_before_mutation(string country, string postal, string website, string error)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), new OrganizationOnboardingOptions());
        var before = org.Version;
        var request = Request(before) with { Country = country, PostalCode = postal, Website = website };
        var action = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, request), CancellationToken.None);
        (await action.Should().ThrowAsync<ValidationApplicationException>()).Which.ErrorKey.Should().Be(error);
        org.Version.Should().Be(before);
    }

    [Theory]
    [InlineData("FR", "06000", "https://example.com")]
    [InlineData("GB", "SW1A 1AA", "https://example.com")]
    [InlineData("FR", "", "")]
    public async Task Valid_optional_contact_fields_are_saved(string country, string postal, string website)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), new OrganizationOnboardingOptions());
        var saved = await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id,
            Request(org.Version) with { Country = country, PostalCode = postal, Website = website }), CancellationToken.None);
        saved.PostalCode.Should().Be(postal);
        saved.Website.Should().Be(website);
    }

    [Theory]
    [InlineData("legal", "ORGANIZATION_LEGAL_NAME_REQUIRED")]
    [InlineData("short", "ORGANIZATION_SHORT_NAME_REQUIRED")]
    [InlineData("country", "ORGANIZATION_COUNTRY_REQUIRED")]
    [InlineData("address", "ORGANIZATION_ADDRESS_REQUIRED")]
    [InlineData("postal", "ORGANIZATION_POSTAL_CODE_REQUIRED")]
    [InlineData("city", "ORGANIZATION_CITY_REQUIRED")]
    [InlineData("email", "ORGANIZATION_EMAIL_REQUIRED")]
    [InlineData("phone", "ORGANIZATION_PHONE_REQUIRED")]
    [InlineData("manager", "ORGANIZATION_MANAGER_REQUIRED")]
    public async Task Complete_identity_cannot_be_cleared(string field, string error)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var options = new OrganizationOnboardingOptions();
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), options);
        var complete = Request(org.Version) with { Address = "10 rue du Test", PostalCode = "06000", City = "Nice", Phone = "0400000002", ManagerName = "Test" };
        var saved = await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, complete), CancellationToken.None);
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeTrue();
        var draft = complete with { ExpectedVersion = saved.Version, Website = "https://example.com" };
        draft = field switch
        {
            "legal" => draft with { LegalName = " " }, "short" => draft with { ShortName = " " },
            "country" => draft with { Country = " " }, "address" => draft with { Address = " " },
            "postal" => draft with { PostalCode = " " }, "city" => draft with { City = " " },
            "email" => draft with { Email = " " }, "phone" => draft with { Phone = " " },
            _ => draft with { ManagerName = " " }
        };
        var action = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, draft), CancellationToken.None);
        (await action.Should().ThrowAsync<ValidationApplicationException>()).Which.ErrorKey.Should().Be(error);
        org.Version.Should().Be(saved.Version);
        org.Website.Should().Be(saved.Website);
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeTrue();
    }

    [Fact]
    public async Task Partial_initial_profile_can_be_saved_then_completed_and_optional_fields_cleared()
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var options = new OrganizationOnboardingOptions();
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), options);
        await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(org.Version)), CancellationToken.None);
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeFalse();
        var complete = Request(org.Version) with { Address = "10 rue du Test", PostalCode = "06000", City = "Nice", Phone = "0400000002", ManagerName = "Test", Website = "https://example.com" };
        await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, complete), CancellationToken.None);
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeTrue();
        await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, complete with { ExpectedVersion = org.Version, Website = "" }), CancellationToken.None);
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeTrue();
        org.Website.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabled_complete_profile_policy_retains_optional_contact_fields()
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var options = new OrganizationOnboardingOptions { RequireCompleteProfile = false };
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), options);
        var complete = Request(org.Version) with { Address = "10 rue du Test", PostalCode = "06000", City = "Nice", Phone = "0400000002", ManagerName = "Test" };
        await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, complete), CancellationToken.None);
        await handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, complete with { ExpectedVersion = org.Version, Address = "" }), CancellationToken.None);
        org.Address.Should().BeEmpty();
        OrganizationOnboardingPolicy.Evaluate(org, options).Ready.Should().BeTrue();
    }

    [Theory]
    [InlineData("country", "ZZ", "ORGANIZATION_COUNTRY_CODE_INVALID")]
    [InlineData("country", "FRA", "ORGANIZATION_COUNTRY_CODE_INVALID")]
    [InlineData("country", "123", "ORGANIZATION_COUNTRY_CODE_INVALID")]
    [InlineData("email", "contactazur", "ORGANIZATION_EMAIL_INVALID")]
    [InlineData("email", "contact@", "ORGANIZATION_EMAIL_INVALID")]
    [InlineData("phone", "abcdefghij", "ORGANIZATION_PHONE_INVALID")]
    [InlineData("phone", "123", "ORGANIZATION_PHONE_INVALID")]
    [InlineData("siret", "123456", "ORGANIZATION_SIRET_INVALID")]
    [InlineData("nda", "ABC", "ORGANIZATION_NDA_INVALID")]
    public async Task Invalid_profile_formats_are_rejected_without_mutation(string field, string value, string error)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var handler = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), new OrganizationOnboardingOptions());
        var before = org.Version;
        var draft = Request(before);
        draft = field switch
        {
            "country" => draft with { Country = value }, "email" => draft with { Email = value },
            "phone" => draft with { Phone = value }, "siret" => draft with { Siret = value },
            _ => draft with { TrainingDeclarationNumber = value }
        };
        var action = () => handler.Handle(new UpdateOrganizationAdministrationCommand(org.Id, draft), CancellationToken.None);
        (await action.Should().ThrowAsync<ValidationApplicationException>()).Which.ErrorKey.Should().Be(error);
        org.Version.Should().Be(before);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Registry_requirements_are_independent_and_missing_identifiers_never_call_registry(bool siret, bool nda)
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var options = new OrganizationOnboardingOptions { RequireCompleteProfile = false, RequireSiretVerification = siret, RequireTrainingDeclarationVerification = nda };
        var verifier = new RegistrySpy();
        var handler = new VerifyOrganizationRegistriesCommandHandler(new OrgRepository(org), new User(org.Id), options, verifier);
        var before = org.Version;
        var status = OrganizationOnboardingPolicy.Evaluate(org, options);
        status.Ready.Should().Be(!siret && !nda);
        status.MissingFields.Contains("siret").Should().Be(siret || nda);
        status.MissingFields.Contains("trainingDeclarationNumber").Should().Be(nda);
        status.SiretStatus.Should().Be("Missing");
        status.NdaStatus.Should().Be("Missing");
        if (siret || nda)
        {
            var action = () => handler.Handle(new VerifyOrganizationRegistriesCommand(org.Id, before), CancellationToken.None);
            (await action.Should().ThrowAsync<ValidationApplicationException>()).Which.ErrorKey.Should().Be("ORGANIZATION_SIRET_REQUIRED");
        }
        else await handler.Handle(new VerifyOrganizationRegistriesCommand(org.Id, before), CancellationToken.None);
        verifier.Calls.Should().Be(0);
        org.Version.Should().Be(before);
    }

    [Fact]
    public async Task Missing_required_nda_does_not_trigger_even_siret_verification()
    {
        var org = Organization.Provision(Guid.NewGuid(), "ORG-S05", "Centre S05", "FR", "owner@domain.test", null);
        var options = new OrganizationOnboardingOptions { RequireSiretVerification = true, RequireTrainingDeclarationVerification = true };
        var update = new UpdateOrganizationAdministrationCommandHandler(new OrgRepository(org), new User(org.Id), options);
        await update.Handle(new UpdateOrganizationAdministrationCommand(org.Id, Request(org.Version) with { Siret = "73282932000074" }), CancellationToken.None);
        var verifier = new RegistrySpy();
        var handler = new VerifyOrganizationRegistriesCommandHandler(new OrgRepository(org), new User(org.Id), options, verifier);
        var before = org.Version;
        var action = () => handler.Handle(new VerifyOrganizationRegistriesCommand(org.Id, before), CancellationToken.None);
        (await action.Should().ThrowAsync<ValidationApplicationException>()).Which.ErrorKey.Should().Be("ORGANIZATION_NDA_REQUIRED");
        verifier.Calls.Should().Be(0);
        org.Version.Should().Be(before);
    }

    private sealed class RegistrySpy : IOrganizationRegistryVerifier
    {
        public int Calls { get; private set; }
        public Task<string> VerifySiretAsync(string siret, CancellationToken ct) { Calls++; return Task.FromResult("Verified"); }
        public Task<string> VerifyNdaAsync(string siret, string nda, CancellationToken ct) { Calls++; return Task.FromResult("Verified"); }
    }

    private static UpdateOrganizationAdministrationRequest Request(uint? expectedVersion) => new(
        "Centre S05", "S05", "", "", "", "", "", "FR", "owner@domain.test", "", "", "",
        "#1456A0", "#F59E0B", "", "Centre", false, true, ["planning"],
        true, true, true, false, true, "fr", "Europe/Paris", "DD/MM/YYYY", "2026-2027",
        true, true, 2, true, true, expectedVersion);

    private sealed class OrgRepository(Organization organization) : IOrganizationRepository
    {
        public Task<Organization?> GetByIdAsync(Guid id, bool isTracking = false, CancellationToken cancellationToken = default)
            => Task.FromResult<Organization?>(id == organization.Id ? organization : null);
        public Task<Organization?> GetByOwnerUserIdAsync(Guid id, bool isTracking = false, CancellationToken cancellationToken = default)
            => Task.FromResult<Organization?>(id == organization.OwnerUserId ? organization : null);
        public Task<bool> CodeExistsAsync(string code, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task AddAsync(Organization x, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IQueryable<Organization> Query(bool isTracking = false) => new[] { organization }.AsQueryable();
        public void Update(Organization x) { }
        public void Remove(Organization x) { }
    }

    private sealed class User(Guid organizationId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => Guid.Empty;
        public Guid? OrganizationId => organizationId;
        public string? Application => "pedagora";
        public string? Email => "test@domain.test";
        public string? DisplayName => "Test";
        public IReadOnlySet<string> Roles => new HashSet<string>();
        public IReadOnlySet<string> Permissions => new HashSet<string>();
        public bool IsPlatformAdministrator => false;
        public IReadOnlyCollection<ContextualScopeAssignment> ContextualScopes => [];
        public bool HasContextualScopeRestrictions => false;
        public bool HasPermission(string code) => false;
        public bool CanViewSite(Guid x) => false;
        public bool CanManageSite(Guid x) => false;
        public bool CanViewProgram(Guid x, Guid y) => false;
        public bool CanManageProgram(Guid x, Guid y) => false;
        public bool CanViewCohort(Guid x, Guid y, Guid z) => false;
        public bool CanManageCohort(Guid x, Guid y, Guid z) => false;
        public bool CanViewExam(Guid x, Guid y, Guid z, Guid t) => false;
        public bool CanManageExam(Guid x, Guid y, Guid z, Guid t) => false;
    }
}
