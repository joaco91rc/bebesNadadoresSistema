using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BebesNadadores.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261223120000_DescuentoHermanoReservaVacante")]
public partial class DescuentoHermanoReservaVacante : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "TipoDescuento", table: "ReservasVacantesCiclo",
            type: "integer", nullable: true);
        migrationBuilder.AddColumn<decimal>(name: "ValorDescuento", table: "ReservasVacantesCiclo",
            type: "numeric(18,2)", precision: 18, scale: 2, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "ValorDescuento", table: "ReservasVacantesCiclo");
        migrationBuilder.DropColumn(name: "TipoDescuento", table: "ReservasVacantesCiclo");
    }
}
