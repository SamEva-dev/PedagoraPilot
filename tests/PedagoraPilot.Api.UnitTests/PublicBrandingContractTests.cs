using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Controllers;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Branding;
using PedagoraPilot.Contracts.Branding;
using PedagoraPilot.Domain.Branding;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class PublicBrandingContractTests
{
    [Theory]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("draft")]
    [InlineData("reset")]
    public async Task No_public_revision_returns_204_without_disclosing_drafts(string scenario)
    {
        var id = Guid.NewGuid();
        var repo = new Repository();
        if (scenario != "unknown") repo.State = OrganizationBranding.Create(id);
        if (scenario is "draft" or "reset")
        {
            repo.Revision = BrandingRevision.Create(id, "{\"name\":\"private\"}");
            repo.State!.SetDraft(repo.Revision.Id);
            if (scenario == "reset")
            {
                repo.State.Publish(repo.Revision.Id);
                repo.State.ResetToNativeTheme();
            }
        }
        var controller = new PublicBrandingController(new BrandingService(repo, null!, null!));
        Assert.IsType<NoContentResult>(await controller.Get(id, default));
        Assert.Equal(0, repo.RevisionReads);
    }

    [Fact]
    public async Task Published_revision_returns_existing_contract_and_is_scoped_to_organization()
    {
        var id = Guid.NewGuid();
        var repo = new Repository { State = OrganizationBranding.Create(id), Revision = BrandingRevision.Create(id, "{\"name\":\"public\"}") };
        repo.State.SetDraft(repo.Revision.Id);
        repo.State.Publish(repo.Revision.Id);
        var service = new BrandingService(repo, null!, null!);
        var controller = new PublicBrandingController(service);
        var result = Assert.IsType<OkObjectResult>(await controller.Get(id, default));
        var dto = Assert.IsType<BrandingRevisionDto>(result.Value);
        Assert.Equal(id, dto.OrganizationId);
        Assert.Equal(repo.Revision.Id, dto.Id);
        Assert.Equal("public", dto.Configuration.GetProperty("name").GetString());
        Assert.IsType<NoContentResult>(await controller.Get(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Repository_failure_is_not_converted_to_204()
    {
        var repo = new Repository { Fail = true };
        var controller = new PublicBrandingController(new BrandingService(repo, null!, null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.Get(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Draft_asset_remains_private()
    {
        var id = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var repo = new Repository { State = OrganizationBranding.Create(id), Revision = BrandingRevision.Create(id, $"{{\"logoAssetId\":\"{assetId}\"}}") };
        repo.State.SetDraft(repo.Revision.Id);
        var service = new BrandingService(repo, null!, null!);
        Assert.False(await service.IsPublishedAssetAsync(id, assetId, default));
        repo.State.Publish(repo.Revision.Id);
        Assert.True(await service.IsPublishedAssetAsync(id, assetId, default));
        Assert.False(await service.IsPublishedAssetAsync(Guid.NewGuid(), assetId, default));
    }

    private sealed class Repository : IBrandingRepository
    {
        public OrganizationBranding? State { get; set; }
        public BrandingRevision? Revision { get; set; }
        public bool Fail { get; init; }
        public int RevisionReads { get; private set; }
        public Task<OrganizationBranding?> GetStateAsync(Guid organizationId, bool isTracking = false, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("Database unavailable");
            Assert.False(isTracking);
            return Task.FromResult(State?.OrganizationId == organizationId ? State : null);
        }
        public Task<BrandingRevision?> GetRevisionAsync(Guid organizationId, Guid revisionId, CancellationToken ct = default)
        {
            RevisionReads++;
            return Task.FromResult(Revision?.OrganizationId == organizationId && Revision.Id == revisionId ? Revision : null);
        }
        public Task<BrandingAsset?> GetAssetAsync(Guid organizationId, Guid assetId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct = default) => throw new NotSupportedException();
        public void Add(OrganizationBranding state) => throw new NotSupportedException();
        public void Add(BrandingRevision revision) => throw new NotSupportedException();
        public void Add(BrandingAsset asset) => throw new NotSupportedException();
    }
}
