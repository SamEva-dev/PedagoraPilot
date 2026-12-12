using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot
{
    /// <inheritdoc />
    public partial class AddOrganizationOnboardingRegistryChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NdaCheckStatus",
                schema: "organization",
                table: "organizations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "NotChecked");

            migrationBuilder.AddColumn<DateTime>(
                name: "NdaCheckedAtUtc",
                schema: "organization",
                table: "organizations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NdaCheckedSiret",
                schema: "organization",
                table: "organizations",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NdaCheckedValue",
                schema: "organization",
                table: "organizations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SiretCheckStatus",
                schema: "organization",
                table: "organizations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "NotChecked");

            migrationBuilder.AddColumn<DateTime>(
                name: "SiretCheckedAtUtc",
                schema: "organization",
                table: "organizations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SiretCheckedValue",
                schema: "organization",
                table: "organizations",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NdaCheckStatus",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "NdaCheckedAtUtc",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "NdaCheckedSiret",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "NdaCheckedValue",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "SiretCheckStatus",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "SiretCheckedAtUtc",
                schema: "organization",
                table: "organizations");

            migrationBuilder.DropColumn(
                name: "SiretCheckedValue",
                schema: "organization",
                table: "organizations");
        }
    }
}
