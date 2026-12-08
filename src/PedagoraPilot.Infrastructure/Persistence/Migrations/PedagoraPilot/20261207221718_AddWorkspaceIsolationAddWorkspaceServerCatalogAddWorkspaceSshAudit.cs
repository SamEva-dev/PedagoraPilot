using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot
{
    /// <inheritdoc />
    public partial class AddWorkspaceIsolationAddWorkspaceServerCatalogAddWorkspaceSshAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccessLifecycleFrom",
                schema: "organization",
                table: "organization_members",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessLifecyclePrimaryRole",
                schema: "organization",
                table: "organization_members",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessLifecycleRoles",
                schema: "organization",
                table: "organization_members",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessLifecycleState",
                schema: "organization",
                table: "organization_members",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingRoleChangeFrom",
                schema: "organization",
                table: "organization_members",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingRoleChangeTo",
                schema: "organization",
                table: "organization_members",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ownership_transfer_intents",
                schema: "organization",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AppId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpectedOwnerRole = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ExpectedTargetRole = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PreviousOwnerRole = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IamCommittedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    IamCancelledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ownership_transfer_intents", x => x.Id);
                    table.CheckConstraint("CK_ownership_transfer_distinct_users", "\"ActorId\" <> \"TargetId\"");
                    table.CheckConstraint("CK_ownership_transfer_positive_version", "\"Version\" > 0");
                    table.CheckConstraint("CK_ownership_transfer_state_dates", "(\"State\" = 0 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NULL AND \"CompletedAtUtc\" IS NULL) OR (\"State\" = 1 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NULL) OR (\"State\" = 2 AND \"IamCancelledAtUtc\" IS NULL AND \"IamCommittedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NOT NULL) OR (\"State\" = 3 AND \"IamCancelledAtUtc\" IS NOT NULL AND \"IamCommittedAtUtc\" IS NULL AND \"CompletedAtUtc\" IS NULL)");
                    table.CheckConstraint("CK_ownership_transfer_valid_ids", "\"Id\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OrganizationId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ActorId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"TargetId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.ForeignKey(
                        name: "FK_ownership_transfer_intents_organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalSchema: "organization",
                        principalTable: "organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ownership_transfer_recovery",
                schema: "organization",
                table: "ownership_transfer_intents",
                columns: new[] { "State", "UpdatedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "UX_ownership_transfer_active_organization",
                schema: "organization",
                table: "ownership_transfer_intents",
                column: "OrganizationId",
                unique: true,
                filter: "\"State\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "UX_ownership_transfer_active_target",
                schema: "organization",
                table: "ownership_transfer_intents",
                column: "TargetId",
                unique: true,
                filter: "\"State\" IN (0, 1)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ownership_transfer_intents",
                schema: "organization");

            migrationBuilder.DropColumn(
                name: "AccessLifecycleFrom",
                schema: "organization",
                table: "organization_members");

            migrationBuilder.DropColumn(
                name: "AccessLifecyclePrimaryRole",
                schema: "organization",
                table: "organization_members");

            migrationBuilder.DropColumn(
                name: "AccessLifecycleRoles",
                schema: "organization",
                table: "organization_members");

            migrationBuilder.DropColumn(
                name: "AccessLifecycleState",
                schema: "organization",
                table: "organization_members");

            migrationBuilder.DropColumn(
                name: "PendingRoleChangeFrom",
                schema: "organization",
                table: "organization_members");

            migrationBuilder.DropColumn(
                name: "PendingRoleChangeTo",
                schema: "organization",
                table: "organization_members");
        }
    }
}
