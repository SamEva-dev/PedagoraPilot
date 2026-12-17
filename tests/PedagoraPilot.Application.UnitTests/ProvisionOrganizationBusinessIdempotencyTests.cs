using DomainRelay.Mapping.Abstractions.Configuration;
using DomainRelay.Mapping.Abstractions.Services;
using FluentAssertions;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Organizations.Provision;
using PedagoraPilot.Contracts.Provisioning;
using PedagoraPilot.Domain.Organizations;
using Xunit;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.UnitTests;

public sealed class ProvisionOrganizationBusinessIdempotencyTests
{
    [Fact]
    public async Task Same_external_owner_must_reuse_existing_organization()
    {
        var ownerUserId = Guid.NewGuid();
        var existing = Organization.Provision(
            ownerUserId,
            "PP-EXISTING",
            "Existing Training Center",
            "FR",
            "owner@example.com",
            null);

        var repository = new FakeOrganizationRepository(existing);
        var mapper = new FakeMapper();
        var members = new FakeMemberRepository();
        var handler = new ProvisionOrganizationCommandHandler(repository, mapper, members);

        var result = await handler.Handle(
            new ProvisionOrganizationCommand(
                ownerUserId,
                "Changed display name",
                "FR",
                "Owner",
                "Example",
                "owner@example.com",
                "+33600000000", InitializeOwnerProjection: true),
            CancellationToken.None);

        result.OrganizationId.Should().Be(existing.Id);
        repository.AddCalls.Should().Be(0);
        members.AddCalls.Should().Be(0);
        members.SyncCalls.Should().Be(0);
        existing.ManagerName.Should().BeEmpty(); // retries do not repair or overwrite existing data
        existing.OwnerEmail.Should().Be("owner@example.com");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_organization_initializes_owner_only_when_requested(bool initializeOwner)
    {
        var ownerId = Guid.NewGuid();
        var repository = new FakeOrganizationRepository(null);
        var members = new FakeMemberRepository();
        var handler = new ProvisionOrganizationCommandHandler(repository, new FakeMapper(), members);
        var result = await handler.Handle(new ProvisionOrganizationCommand(ownerId, "New center", "FR",
            "Owner", "Example", "owner@example.com", null, InitializeOwnerProjection: initializeOwner), CancellationToken.None);
        repository.AddCalls.Should().Be(1);
        result.OrganizationId.Should().Be(repository.Created!.Id);
        repository.Created.ManagerName.Should().Be("Owner Example");
        repository.Created.OwnerEmail.Should().Be("owner@example.com");
        repository.Created.ShortName.Should().Be("New center");
        repository.Created.CountryCode.Should().Be("FR");
        repository.Created.Address.Should().BeEmpty();
        members.AddCalls.Should().Be(initializeOwner ? 1 : 0);
        members.SyncCalls.Should().Be(initializeOwner ? 1 : 0);
        if (initializeOwner)
        {
            members.Created!.OrganizationId.Should().Be(result.OrganizationId);
            members.Created.AuthGateUserId.Should().Be(ownerId);
            members.Created.IsActive.Should().BeTrue();
            members.Roles.Should().Equal(PedagoraPilotRoleCodes.OrganizationAdministrator);
            members.ProfileActive.Should().BeTrue();
        }
    }

    [Fact]
    public async Task Verified_oidc_display_name_is_not_duplicated_and_phone_is_retained()
    {
        var repository = new FakeOrganizationRepository(null);
        var handler = new ProvisionOrganizationCommandHandler(repository, new FakeMapper(), new FakeMemberRepository());
        await handler.Handle(new ProvisionOrganizationCommand(Guid.NewGuid(), "Center", "BE",
            "Marie Dupont", "Marie Dupont", "MARIE@example.com", "+32400000000", RequireNew: true,
            VerifiedOwnerDisplayName: "Marie Dupont"), CancellationToken.None);
        repository.Created!.ManagerName.Should().Be("Marie Dupont");
        repository.Created.OwnerEmail.Should().Be("marie@example.com");
        repository.Created.OwnerPhone.Should().Be("+32400000000");
        repository.Created.CountryCode.Should().Be("BE");
    }

    [Fact]
    public void Provisioning_manager_name_respects_database_limit()
    {
        var org = Organization.Provision(Guid.NewGuid(), "PP-LONG", "Center", "FR", "owner@example.com", null,
            new string('A', 159) + "😀");
        org.ManagerName.Should().Be(new string('A', 159));
    }

    [Fact]
    public async Task Additional_organizations_use_distinct_operation_ids_and_replay_without_new_grants()
    {
        var owner = Guid.NewGuid();
        var original = Organization.Provision(owner, "PP-FIRST", "First", "FR", "owner@example.com", null);
        var repository = new FakeOrganizationRepository(original);
        var members = new FakeMemberRepository();
        var handler = new ProvisionOrganizationCommandHandler(repository, new FakeMapper(), members);
        var operation = Guid.NewGuid();
        var command = new ProvisionOrganizationCommand(owner, "Second", "FR", "Owner", "Example",
            "owner@example.com", null, InitializeOwnerProjection: true, AdditionalProvisioningOperationId: operation);
        var second = await handler.Handle(command, CancellationToken.None);
        (await handler.Handle(command, CancellationToken.None)).OrganizationId.Should().Be(second.OrganizationId);
        second.OrganizationId.Should().Be(operation).And.NotBe(original.Id);
        repository.AddCalls.Should().Be(1);
        members.AddCalls.Should().Be(1);
        var third = await handler.Handle(command with { LegalName = "Third", AdditionalProvisioningOperationId = Guid.NewGuid() }, CancellationToken.None);
        third.OrganizationId.Should().NotBe(second.OrganizationId);
        repository.AddCalls.Should().Be(2);
        members.AddCalls.Should().Be(2);
        original.LegalName.Should().Be("First");
    }

    private sealed class FakeMemberRepository : IOrganizationMemberRepository
    {
        public int AddCalls { get; private set; }
        public int SyncCalls { get; private set; }
        public OrganizationMember? Created { get; private set; }
        public IReadOnlyCollection<string> Roles { get; private set; } = Array.Empty<string>();
        public bool ProfileActive { get; private set; }
        public Task AddAsync(OrganizationMember entity, CancellationToken cancellationToken = default)
        { AddCalls++; Created = entity; return Task.CompletedTask; }
        public Task SyncRoleProfilesAsync(OrganizationMember member, IReadOnlyCollection<string> roles, bool active, CancellationToken cancellationToken = default)
        { member.Should().BeSameAs(Created); SyncCalls++; Roles = roles; ProfileActive = active; return Task.CompletedTask; }
        public IQueryable<OrganizationMember> Query(bool isTracking = false) => throw new NotSupportedException();
        public Task<OrganizationMember?> GetByIdAsync(OrganizationMemberId id, bool isTracking = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OrganizationMember?> GetByAuthGateUserAsync(Guid organizationId, Guid authGateUserId, bool isTracking = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> HasMemberEmailAsync(Guid organizationId, string normalizedEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<Guid>> ListActiveOrganizationIdsByAuthGateUserAsync(Guid authGateUserId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<MemberDirectoryEntry>> GetTrainerDirectoryAsync(Guid organizationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<MemberDirectoryEntry>> GetStudentDirectoryAsync(Guid organizationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> GetRoleCodesAsync(Guid organizationId, Guid authGateUserId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> CountActiveRoleAsync(Guid organizationId, string roleCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Update(OrganizationMember entity) => throw new NotSupportedException();
        public void Remove(OrganizationMember entity) => throw new NotSupportedException();
    }

    private sealed class FakeOrganizationRepository(Organization? existing)
        : IOrganizationRepository
    {
        public int AddCalls { get; private set; }
        public Organization? Created { get; private set; }

        public Task<Organization?> GetByOwnerUserIdAsync(
            Guid ownerUserId,
            bool isTracking = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<Organization?>(
                existing?.OwnerUserId == ownerUserId ? existing : null);

        public Task<bool> CodeExistsAsync(
            string code,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task AddAsync(
            Organization organization,
            CancellationToken cancellationToken = default)
        {
            AddCalls++;
            Created = organization;
            return Task.CompletedTask;
        }

        public IQueryable<Organization> Query(bool isTracking = false)
            => existing is null ? Array.Empty<Organization>().AsQueryable() : new[] { existing }.AsQueryable();

        public Task<Organization?> GetByIdAsync(
            Guid id,
            bool isTracking = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<Organization?>(existing?.Id == id ? existing : Created?.Id == id ? Created : null);

        public void Update(Organization entity)
        {
            throw new NotImplementedException();
        }

        public void Remove(Organization entity)
        {
            throw new NotImplementedException();
        }
    }

    private sealed class FakeMapper : IObjectMapper
    {
        public TDestination Map<TDestination>(object source)
            => (TDestination)(object)new ProvisionOrganizationResponse
            {
                OrganizationId = ((Organization)source).Id,
                Code = ((Organization)source).Code.Value,
                Name = ((Organization)source).LegalName,
                Status = ((Organization)source).Status.ToString()
            };

        public TDestination Map<TSource, TDestination>(TSource source)
            => Map<TDestination>(source!);

        public void Map<TSource, TDestination>(TSource source, TDestination destination)
            => throw new NotSupportedException();

        public TDestination Map<TDestination>(object source, Action<IMappingOperationOptions> options)
        {
            throw new NotImplementedException();
        }

        public TDestination Map<TSource, TDestination>(TSource source, Action<IMappingOperationOptions> options)
        {
            throw new NotImplementedException();
        }

        public TDestination Map<TSource, TDestination>(TSource source, TDestination destination, Action<IMappingOperationOptions> options)
        {
            throw new NotImplementedException();
        }

        public object? Map(object? source, Type sourceType, Type destinationType)
        {
            throw new NotImplementedException();
        }

        public object? Map(object? source, Type sourceType, Type destinationType, Action<IMappingOperationOptions> options)
        {
            throw new NotImplementedException();
        }

        public object? Map(object? source, object destination, Type sourceType, Type destinationType)
        {
            throw new NotImplementedException();
        }

        public object? Map(object? source, object destination, Type sourceType, Type destinationType, Action<IMappingOperationOptions> options)
        {
            throw new NotImplementedException();
        }

        TDestination IObjectMapper.Map<TSource, TDestination>(TSource source, TDestination destination)
        {
            throw new NotImplementedException();
        }
    }
}
