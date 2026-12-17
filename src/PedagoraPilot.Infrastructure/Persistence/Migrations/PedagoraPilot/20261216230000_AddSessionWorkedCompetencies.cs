using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot;

public partial class AddSessionWorkedCompetencies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid[]>(name: "WorkedCompetencyIds", schema: "training", table: "training_sessions",
            type: "uuid[]", nullable: false, defaultValueSql: "'{}'::uuid[]");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM training.training_sessions WHERE cardinality(\"WorkedCompetencyIds\") > 0) THEN RAISE EXCEPTION 'SESSION_COMPETENCIES_ROLLBACK_REQUIRES_RECONCILIATION'; END IF; END $$;");
        migrationBuilder.DropColumn(name: "WorkedCompetencyIds", schema: "training", table: "training_sessions");
    }
}
