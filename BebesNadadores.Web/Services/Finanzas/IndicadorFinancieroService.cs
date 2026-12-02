using BebesNadadores.Domain.Enums;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Web.Services.Finanzas;

public enum IndicadorFinancieroTipo
{
    Revisar,
    AlDia,
    DebeUna,
    DebeVarias,
    PendienteEnTermino
}

public sealed record IndicadorFinancieroDto(
    IndicadorFinancieroTipo Tipo,
    int CuotasVencidas,
    decimal SaldoVencido,
    string Motivo,
    bool RequiereRevision = false)
{
    public bool TieneCuotaMesVigente { get; init; }
}

public sealed class RevisionFinancieraManualDto
{
    public Guid BebeId { get; set; }
    public DateOnly FechaCorte { get; set; }
}

public interface IIndicadorFinancieroService
{
    Task ConfirmarRevisionAsync(Guid bebeId, Guid usuarioId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, IndicadorFinancieroDto>> ObtenerAsync(
        IReadOnlyCollection<Guid> bebeIds,
        CancellationToken ct = default);
}

/// <summary>
/// Indicadores informativos basados en deuda actual de PostgreSQL y la evidencia
/// de incertidumbre histórica persistida al finalizar la migración.
/// Si falta la conciliación validada, NO se muestra "Al día".
/// </summary>
public sealed class IndicadorFinancieroService(
    IDbContextFactory<AppDbContext> factory) : IIndicadorFinancieroService
{
    private static DateOnly HoyArgentina()
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires");
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        }
        catch (TimeZoneNotFoundException)
        {
            return DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-3));
        }
    }

    public async Task ConfirmarRevisionAsync(Guid bebeId, Guid usuarioId, CancellationToken ct = default)
    {
        if (bebeId == Guid.Empty || usuarioId == Guid.Empty) throw new InvalidOperationException("Debe informarse el alumno y usuario revisor.");
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!await db.Bebes.AnyAsync(x => x.Id == bebeId, ct)) throw new InvalidOperationException("No se encontró el alumno.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "RevisionesFinancierasManuales" ("Id", "BebeId", "FechaCorte", "UsuarioId")
            VALUES ({Guid.NewGuid()}, {bebeId}, {HoyArgentina()}, {usuarioId})
            """, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, IndicadorFinancieroDto>> ObtenerAsync(
        IReadOnlyCollection<Guid> bebeIds,
        CancellationToken ct = default)
    {
        var ids = bebeIds.Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, IndicadorFinancieroDto>();

        var hoy = HoyArgentina();
        await using var db = await factory.CreateDbContextAsync(ct);
        var periodoActual = new DateOnly(hoy.Year, hoy.Month, 1);
        var diaVencimiento = await db.ConfiguracionesSistema.AsNoTracking()
            .Where(x => x.Id == ConfiguracionSistema.RegistroUnicoId)
            .Select(x => (int?)x.DiaVencimientoCuota)
            .SingleOrDefaultAsync(ct) ?? 10;
        var snapshots = await db.ConciliacionesFinancierasBebes
            .AsNoTracking()
            .Where(x => ids.Contains(x.BebeId))
            .ToDictionaryAsync(x => x.BebeId, ct);
        var revisiones = (await db.Database.SqlQuery<RevisionFinancieraManualDto>($"""
            SELECT "BebeId", MAX("FechaCorte") AS "FechaCorte"
            FROM "RevisionesFinancierasManuales" WHERE "BebeId" = ANY({ids}) GROUP BY "BebeId"
            """).ToListAsync(ct)).ToDictionary(x => x.BebeId, x => x.FechaCorte);
        var cuotas = await db.Cuotas.AsNoTracking()
            .Where(c => ids.Contains(c.Inscripcion.BebeId) && c.Estado != EstadoCuota.Anulada && c.Periodo <= periodoActual)
            .Select(c => new
            {
                c.Inscripcion.BebeId,
                c.Periodo,
                c.FechaVencimiento,
                c.Importe,
                Pagado = c.Imputaciones.Sum(i => (decimal?)i.Importe) ?? 0m
            })
            .ToListAsync(ct);

        var porBebe = cuotas.GroupBy(x => x.BebeId).ToDictionary(x => x.Key, x => x.ToArray());
        var resultado = new Dictionary<Guid, IndicadorFinancieroDto>(ids.Length);

        foreach (var id in ids)
        {
            snapshots.TryGetValue(id, out var snapshot);
            var hayRevision = revisiones.TryGetValue(id, out var fechaRevision) && (snapshot is null || fechaRevision >= snapshot.FechaCorte);
            porBebe.TryGetValue(id, out var filas);
            filas ??= [];
            // Los importes de Cuota ya son netos de bonificaciones.
            // No contamos períodos futuros ni duplicamos un mismo mes.
            var pendientes = filas.Where(x => x.Importe - x.Pagado > 0.005m).ToArray();
            var vencidas = pendientes.Where(x => x.FechaVencimiento < hoy)
                .GroupBy(x => x.Periodo).ToArray();
            var cantidad = vencidas.Length;
            var saldo = vencidas.Sum(g => g.Sum(x => Math.Max(0m, x.Importe - x.Pagado)));
            var pendientesActuales = pendientes.Where(x => x.Periodo == periodoActual).ToArray();
            var periodosAdeudados = pendientes.Select(x => x.Periodo).Distinct().Count();

            // La incertidumbre histórica no oculta un saldo real conocido.
            // Conservamos el indicador de revisión por separado para los filtros
            // y para no enviar recordatorios sin conciliación.
            var requiereRevision = !hayRevision && (snapshot is null || snapshot.MesesVencidosSinConciliar > 0);
            if (hayRevision || snapshot is not null)
            {
                var corte = hayRevision ? fechaRevision : snapshot!.FechaCorte;
                var periodo = new DateOnly(corte.Year, corte.Month, 1);
                while (periodo <= periodoActual)
                {
                    var vence = new DateOnly(periodo.Year, periodo.Month,
                        Math.Min(diaVencimiento, DateTime.DaysInMonth(periodo.Year, periodo.Month)));
                    if (vence > corte && vence < hoy && !filas.Any(x => x.Periodo == periodo))
                        requiereRevision = true;
                    if (periodo == periodoActual) break;
                    periodo = periodo.AddMonths(1);
                }
            }

            var avisoRevision = requiereRevision ? " También existen períodos históricos sin conciliar." : "";
            if (periodosAdeudados >= 2)
            {
                resultado[id] = new(IndicadorFinancieroTipo.DebeVarias, cantidad, saldo,
                    $"{periodosAdeudados} períodos con saldo pendiente; {cantidad} vencido(s)." + avisoRevision, requiereRevision);
            }
            else if (cantidad == 1)
            {
                resultado[id] = new(IndicadorFinancieroTipo.DebeUna, cantidad, saldo,
                    "Una cuota vencida con saldo pendiente." + avisoRevision, requiereRevision);
            }
            else if (pendientesActuales.Length > 0)
            {
                var vence = pendientesActuales.Min(x => x.FechaVencimiento);
                resultado[id] = new(IndicadorFinancieroTipo.PendienteEnTermino, 0, 0m,
                    $"Cuota del mes pendiente, todavía en término. Vence el {vence:dd/MM/yyyy}." + avisoRevision, requiereRevision);
            }
            else if (requiereRevision)
            {
                resultado[id] = new(IndicadorFinancieroTipo.Revisar, cantidad, saldo,
                    "Existen períodos sin conciliar. Verificar la cuenta corriente.", true);
            }
            else
            {
                resultado[id] = new(IndicadorFinancieroTipo.AlDia, 0, 0m,
                    $"Sin deuda vencida ni cuota del mes pendiente al {hoy:dd/MM/yyyy}.");
            }

            resultado[id] = resultado[id] with
            {
                TieneCuotaMesVigente = filas.Any(x => x.Periodo == periodoActual)
            };
        }
        return resultado;
    }

}
