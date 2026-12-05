using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace BebesNadadores.Infrastructure.Persistence.Migrations;
[DbContext(typeof(AppDbContext))]
[Migration("20261204210000_LimiteTransferencias")]
public class LimiteTransferencias : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        m.AddColumn<int>(name: "LimiteTransferenciasMensual", table: "CuentasBancarias", type: "integer", nullable: false, defaultValue: 45);
        m.AddColumn<int>(name: "BecaPorcentaje", table: "Inscripciones", type: "integer", nullable: false, defaultValue: 0);
        m.AddColumn<System.DateOnly>(name: "BecaDesde", table: "Inscripciones", type: "date", nullable: true);
        m.AddColumn<System.DateOnly>(name: "BecaHasta", table: "Inscripciones", type: "date", nullable: true);
        m.AddColumn<string>(name: "BecaMotivo", table: "Inscripciones", type: "text", nullable: true);
        m.AddColumn<bool>(name: "BecaActiva", table: "Inscripciones", type: "boolean", nullable: false, defaultValue: false);
        m.AddColumn<System.Guid>(name: "CuentaTransferenciaId", table: "Bebes", type: "uuid", nullable: true);
        m.CreateIndex(name: "IX_Bebes_CuentaTransferenciaId", table: "Bebes", column: "CuentaTransferenciaId");
        m.AddForeignKey(name: "FK_Bebes_CuentasBancarias_CuentaTransferenciaId", table: "Bebes", column: "CuentaTransferenciaId", principalTable: "CuentasBancarias", principalColumn: "Id", onDelete: ReferentialAction.SetNull);
    }
    protected override void Down(MigrationBuilder m)
    {
        foreach (var campo in new[] { "BecaPorcentaje", "BecaDesde", "BecaHasta", "BecaMotivo", "BecaActiva" }) m.DropColumn(name: campo, table: "Inscripciones");
        m.DropForeignKey(name: "FK_Bebes_CuentasBancarias_CuentaTransferenciaId", table: "Bebes");
        m.DropIndex(name: "IX_Bebes_CuentaTransferenciaId", table: "Bebes");
        m.DropColumn(name: "CuentaTransferenciaId", table: "Bebes");
        m.DropColumn(name: "LimiteTransferenciasMensual", table: "CuentasBancarias");
    }
}
