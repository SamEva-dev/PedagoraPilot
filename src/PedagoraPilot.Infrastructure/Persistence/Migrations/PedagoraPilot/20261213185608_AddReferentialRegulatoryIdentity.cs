using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot
{
    /// <inheritdoc />
    public partial class AddReferentialRegulatoryIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "certifier",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(240)",
                maxLength: 240,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "formacode",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nsf_code",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "official_source",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "previous_certification_code",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "qualification_level",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "registry",
                schema: "catalog",
                table: "referential_versions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "regulatory_from",
                schema: "catalog",
                table: "referential_versions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "regulatory_to",
                schema: "catalog",
                table: "referential_versions",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "certifier",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "formacode",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "nsf_code",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "official_source",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "previous_certification_code",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "qualification_level",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "registry",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "regulatory_from",
                schema: "catalog",
                table: "referential_versions");

            migrationBuilder.DropColumn(
                name: "regulatory_to",
                schema: "catalog",
                table: "referential_versions");
        }
    }
}
