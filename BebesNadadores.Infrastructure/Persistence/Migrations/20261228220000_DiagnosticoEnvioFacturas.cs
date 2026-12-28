using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BebesNadadores.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228220000_DiagnosticoEnvioFacturas")]
public sealed class DiagnosticoEnvioFacturas : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""ALTER TABLE IF EXISTS "FacturasFiscales" ADD COLUMN IF NOT EXISTS "MotivoEstado" text;""");

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""ALTER TABLE IF EXISTS "FacturasFiscales" DROP COLUMN IF EXISTS "MotivoEstado";""");
}
