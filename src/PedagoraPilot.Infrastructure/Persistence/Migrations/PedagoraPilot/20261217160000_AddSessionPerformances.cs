using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PedagoraPilot.Infrastructure.Persistence.Migrations.PedagoraPilot;
public partial class AddSessionPerformances : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "PerformancesJson", schema: "training", table: "training_sessions",
            type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM training.training_sessions WHERE \"PerformancesJson\" <> '[]'::jsonb) THEN RAISE EXCEPTION 'SESSION_PERFORMANCES_ROLLBACK_REQUIRES_RECONCILIATION'; END IF; END $$;");
        migrationBuilder.DropColumn(name: "PerformancesJson", schema: "training", table: "training_sessions");
    }
}
