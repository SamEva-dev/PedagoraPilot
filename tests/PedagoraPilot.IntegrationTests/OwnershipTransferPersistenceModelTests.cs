using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Infrastructure.Persistence;
using Xunit;

namespace PedagoraPilot.IntegrationTests;

public sealed class OwnershipTransferPersistenceModelTests
{
    [Fact]
    public void Model_has_typed_id_concurrency_and_filtered_reservations()
    {
        // Metadata only: no connection or database creation is performed.
        using var db = new PedagoraPilotDbContext(new DbContextOptionsBuilder<PedagoraPilotDbContext>()
            .UseNpgsql("Host=localhost;Database=metadata_only;Username=unused;Password=unused").Options);
        var entity = db.Model.FindEntityType(typeof(OwnershipTransferIntent))!;
        Assert.Equal("organization", entity.GetSchema());
        Assert.Equal("ownership_transfer_intents", entity.GetTableName());
        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(OwnershipTransferIntent.Id))!.GetValueConverter()!.ProviderClrType);
        Assert.True(entity.FindProperty(nameof(OwnershipTransferIntent.Version))!.IsConcurrencyToken);
        var indexes = entity.GetIndexes().ToArray();
        Assert.Contains(indexes, x => x.IsUnique && x.GetDatabaseName() == "UX_ownership_transfer_active_organization" && x.GetFilter() == "\"State\" IN (0, 1)");
        Assert.Contains(indexes, x => x.IsUnique && x.GetDatabaseName() == "UX_ownership_transfer_active_target" && x.GetFilter() == "\"State\" IN (0, 1)");
        Assert.Contains(entity.GetForeignKeys(), x => x.PrincipalEntityType.ClrType == typeof(PedagoraPilot.Domain.Organizations.Organization) && x.DeleteBehavior == DeleteBehavior.Restrict);
    }
}
