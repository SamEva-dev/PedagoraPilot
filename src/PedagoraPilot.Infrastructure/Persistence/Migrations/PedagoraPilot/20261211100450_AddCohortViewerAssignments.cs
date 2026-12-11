using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot
{
    /// <inheritdoc />
    public partial class AddCohortViewerAssignments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "cohort_viewer_assignments",
                schema: "training",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CohortId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthGateUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cohort_viewer_assignments", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_cohort_viewer_assignments_OrganizationId_AuthGateUserId_IsA~",
                schema: "training",
                table: "cohort_viewer_assignments",
                columns: new[] { "OrganizationId", "AuthGateUserId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_cohort_viewer_assignments_OrganizationId_CohortId_AuthGateU~",
                schema: "training",
                table: "cohort_viewer_assignments",
                columns: new[] { "OrganizationId", "CohortId", "AuthGateUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_cohort_viewer_assignments_OrganizationId_CohortId_IsActive",
                schema: "training",
                table: "cohort_viewer_assignments",
                columns: new[] { "OrganizationId", "CohortId", "IsActive" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cohort_viewer_assignments",
                schema: "training");
        }
    }
}
