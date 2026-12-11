using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot
{
    /// <inheritdoc />
    public partial class AddAccessReinvitationBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReinvitedAuthGateUserId",
                schema: "organization",
                table: "access_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReinvitedMemberVersion",
                schema: "organization",
                table: "access_invitations",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_access_invitations_OrganizationId_ReinvitedAuthGateUserId_S~",
                schema: "organization",
                table: "access_invitations",
                columns: new[] { "OrganizationId", "ReinvitedAuthGateUserId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_access_invitations_OrganizationId_ReinvitedAuthGateUserId_S~",
                schema: "organization",
                table: "access_invitations");

            migrationBuilder.DropColumn(
                name: "ReinvitedAuthGateUserId",
                schema: "organization",
                table: "access_invitations");

            migrationBuilder.DropColumn(
                name: "ReinvitedMemberVersion",
                schema: "organization",
                table: "access_invitations");
        }
    }
}
