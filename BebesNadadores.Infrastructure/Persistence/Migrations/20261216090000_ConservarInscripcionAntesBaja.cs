using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BebesNadadores.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261216090000_ConservarInscripcionAntesBaja")]
public sealed class ConservarInscripcionAntesBaja : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "EstadoAntesBaja", table: "Inscripciones", type: "integer", nullable: true);
        migrationBuilder.AddColumn<DateOnly>(name: "FechaFinAntesBaja", table: "Inscripciones", type: "date", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(name: "BajaRegistradaUtc", table: "Inscripciones", type: "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "EstadoAntesBaja", table: "Inscripciones");
        migrationBuilder.DropColumn(name: "FechaFinAntesBaja", table: "Inscripciones");
        migrationBuilder.DropColumn(name: "BajaRegistradaUtc", table: "Inscripciones");
    }
}
