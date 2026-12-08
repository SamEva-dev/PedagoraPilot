using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;

namespace PedagoraPilot.Infrastructure.Persistence.Configurations;

/// <summary>Persistence only. These constraints do not replace the reservation coordinator.</summary>
public sealed class OwnershipTransferIntentConfiguration : IEntityTypeConfiguration<OwnershipTransferIntent>
{
    public void Configure(EntityTypeBuilder<OwnershipTransferIntent> b)
    {
        b.ToTable("ownership_transfer_intents", SchemaNames.Organization, table =>
        {
            table.HasCheckConstraint("CK_ownership_transfer_distinct_users", "\"ActorId\" <> \"TargetId\"");
            table.HasCheckConstraint("CK_ownership_transfer_valid_ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OrganizationId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ActorId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"TargetId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("CK_ownership_transfer_state_dates", "(\"State\" = 0 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NULL AND \"CompletedAtUtc\" IS NULL) OR (\"State\" = 1 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NULL) OR (\"State\" = 2 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NOT NULL) OR (\"State\" = 3 AND \"IamCancelledAtUtc\" IS NOT NULL AND \"IamCommittedAtUtc\" IS NULL AND \"CompletedAtUtc\" IS NULL)");
            table.HasCheckConstraint("CK_ownership_transfer_positive_version", "\"Version\" > 0");
        });
        b.HasKey(x => x.Id);
        b.Ignore(x => x.DomainEvents);
        b.Property(x => x.Id).HasConversion(x => x.Value, x => new OwnershipTransferId(x)).ValueGeneratedNever();
        b.Property(x => x.AppId).HasMaxLength(64).IsRequired();
        b.Property(x => x.OrganizationId).IsRequired();
        b.Property(x => x.ActorId).IsRequired();
        b.Property(x => x.TargetId).IsRequired();
        b.Property(x => x.ExpectedOwnerRole).HasMaxLength(128).IsRequired();
        b.Property(x => x.ExpectedTargetRole).HasMaxLength(128).IsRequired();
        b.Property(x => x.PreviousOwnerRole).HasMaxLength(128).IsRequired();
        b.Property(x => x.State).HasConversion<int>().IsRequired();
        b.Property(x => x.CreatedAtUtc).IsRequired();
        b.Property(x => x.UpdatedAtUtc).IsRequired();
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        // Reserved and IamCommitted both retain reservations. Completed is historical.
        b.HasIndex(x => x.OrganizationId).IsUnique().HasFilter("\"State\" IN (0, 1)")
            .HasDatabaseName("UX_ownership_transfer_active_organization");
        // OwnerUserId is unique product-wide. Prevent two simultaneous intents targeting one user.
        b.HasIndex(x => x.TargetId).IsUnique().HasFilter("\"State\" IN (0, 1)")
            .HasDatabaseName("UX_ownership_transfer_active_target");
        b.HasIndex(x => new { x.State, x.UpdatedAtUtc, x.Id }).HasDatabaseName("IX_ownership_transfer_recovery");
    }
}
