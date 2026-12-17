using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot;
public partial class AllowMultipleOwnedOrganizations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_organizations_OwnerUserId", schema: "organization", table: "organizations");
        migrationBuilder.CreateIndex(name: "IX_organizations_OwnerUserId", schema: "organization", table: "organizations", column: "OwnerUserId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM organization.organizations GROUP BY \"OwnerUserId\" HAVING count(*) > 1) THEN RAISE EXCEPTION 'MULTIPLE_OWNERS_ROLLBACK_REQUIRES_RECONCILIATION'; END IF; END $$;");
        migrationBuilder.DropIndex(name: "IX_organizations_OwnerUserId", schema: "organization", table: "organizations");
        migrationBuilder.CreateIndex(name: "IX_organizations_OwnerUserId", schema: "organization", table: "organizations", column: "OwnerUserId", unique: true);
    }
}
