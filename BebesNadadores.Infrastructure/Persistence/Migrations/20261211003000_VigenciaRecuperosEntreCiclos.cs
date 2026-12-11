using System;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BebesNadadores.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261211003000_VigenciaRecuperosEntreCiclos")]
public partial class VigenciaRecuperosEntreCiclos : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>(name: "FechaVencimientoBase", table: "Recuperaciones", type: "date", nullable: true);
        // No reactivar anulados, utilizados ni vencidos. Mantener plazos particulares.
        migrationBuilder.Sql("""
            UPDATE "Recuperaciones" SET "FechaVencimientoBase" = "FechaVencimiento"
            WHERE "Estado" IN (1, 2)
              AND "FechaVencimiento" >= (CURRENT_TIMESTAMP AT TIME ZONE 'America/Argentina/Buenos_Aires')::date;
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE "Recuperaciones" SET "FechaVencimiento" = "FechaVencimientoBase"
            WHERE "FechaVencimientoBase" IS NOT NULL AND "Estado" IN (1, 2);
            """);
        migrationBuilder.DropColumn(name: "FechaVencimientoBase", table: "Recuperaciones");
    }
}
