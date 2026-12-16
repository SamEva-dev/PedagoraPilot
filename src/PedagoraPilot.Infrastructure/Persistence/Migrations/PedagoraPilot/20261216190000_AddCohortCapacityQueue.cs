using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot;

public partial class AddCohortCapacityQueue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(name: "AssignmentAuthGateUserId", schema: "organization", table: "access_invitations", type: "uuid", nullable: true);
        migrationBuilder.CreateIndex(name: "IX_access_invitations_capacity_queue", schema: "organization", table: "access_invitations",
            columns: new[] { "OrganizationId", "CohortId", "Status", "CreatedAtUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Waiting invitations cannot be interpreted safely by the older enum/model.
        // Require an explicit administrative reconciliation instead of deleting candidates.
        migrationBuilder.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM organization.access_invitations WHERE "Status" = 'WaitingForCapacity' OR "AssignmentAuthGateUserId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'CAPACITY_QUEUE_ROLLBACK_REQUIRES_RECONCILIATION';
                END IF;
            END $$;
            """);
        migrationBuilder.DropIndex(name: "IX_access_invitations_capacity_queue", schema: "organization", table: "access_invitations");
        migrationBuilder.DropColumn(name: "AssignmentAuthGateUserId", schema: "organization", table: "access_invitations");
    }
}
