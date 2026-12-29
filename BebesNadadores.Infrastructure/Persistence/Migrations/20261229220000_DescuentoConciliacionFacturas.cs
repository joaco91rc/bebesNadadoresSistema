using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BebesNadadores.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229220000_DescuentoConciliacionFacturas")]
public sealed class DescuentoConciliacionFacturas : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            ALTER TABLE IF EXISTS "FacturasFiscales"
                ADD COLUMN IF NOT EXISTS "DescuentoConciliacion" numeric(18,2) NOT NULL DEFAULT 0,
                ADD COLUMN IF NOT EXISTS "DescuentoConciliacionSuma" boolean NOT NULL DEFAULT false,
                ADD COLUMN IF NOT EXISTS "MotivoDescuentoConciliacion" text,
                ADD COLUMN IF NOT EXISTS "DescuentoConciliacionUsuarioId" uuid,
                ADD COLUMN IF NOT EXISTS "DescuentoConciliacionUtc" timestamptz;
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            ALTER TABLE IF EXISTS "FacturasFiscales"
                DROP COLUMN IF EXISTS "DescuentoConciliacion",
                DROP COLUMN IF EXISTS "DescuentoConciliacionSuma",
                DROP COLUMN IF EXISTS "MotivoDescuentoConciliacion",
                DROP COLUMN IF EXISTS "DescuentoConciliacionUsuarioId",
                DROP COLUMN IF EXISTS "DescuentoConciliacionUtc";
            """);
}
