using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Recuperos;

// Los dias del receso entre ciclos no consumen vigencia. La fecha base
// conserva el plazo original y evita volver a sumar el receso cada vez.
public static class VigenciaRecuperos
{
    public static Task<List<CicloLectivo>> ObtenerCiclosAsync(AppDbContext db, CancellationToken ct) =>
        db.CiclosLectivos.AsNoTracking().OrderBy(x => x.FechaInicio).ToListAsync(ct);

    private static (DateOnly Desde, DateOnly Hasta) Receso(int anio, IReadOnlyList<CicloLectivo> ciclos)
    {
        var fin = ciclos.Where(c => c.Anio == anio).Select(c => (DateOnly?)c.FechaFin).Max()
            ?? new DateOnly(anio, 12, 31);
        var siguiente = ciclos.Where(c => c.Anio == anio + 1).Select(c => (DateOnly?)c.FechaInicio).Min()
            ?? new DateOnly(anio + 1, 2, 1);
        return (fin.AddDays(1), siguiente.AddDays(-1));
    }

    public static DateOnly Calcular(DateOnly origen, DateOnly fechaBase, IReadOnlyList<CicloLectivo> ciclos)
    {
        if (fechaBase <= origen) return fechaBase;
        var vence = fechaBase;
        for (var anio = Math.Max(1, origen.Year - 1); anio <= vence.Year && anio < 9999; anio++)
        {
            var (desde, hasta) = Receso(anio, ciclos);
            var inicio = desde > origen ? desde : origen.AddDays(1);
            if (inicio > hasta || inicio > vence) continue;
            vence = vence.AddDays(hasta.DayNumber - inicio.DayNumber + 1);
        }
        return vence;
    }

    public static int DiasRestantes(DateOnly hoy, DateOnly vence, IReadOnlyList<CicloLectivo> ciclos)
    {
        var dias = vence.DayNumber - hoy.DayNumber;
        if (dias <= 0) return dias;
        for (var anio = Math.Max(1, hoy.Year - 1); anio <= vence.Year && anio < 9999; anio++)
        {
            var (desde, hasta) = Receso(anio, ciclos);
            var inicio = desde > hoy ? desde : hoy.AddDays(1);
            var fin = hasta < vence ? hasta : vence;
            if (inicio <= fin) dias -= fin.DayNumber - inicio.DayNumber + 1;
        }
        return dias;
    }

    public static async Task ActualizarAsync(AppDbContext db, CancellationToken ct, Guid? bebeId = null)
    {
        var ciclos = await ObtenerCiclosAsync(db, ct);
        var activos = await db.Recuperaciones.Where(x => (!bebeId.HasValue || x.BebeId == bebeId.Value) && x.FechaVencimientoBase.HasValue
            && (x.Estado == EstadoRecuperacion.Disponible || x.Estado == EstadoRecuperacion.Reservada)).ToListAsync(ct);
        var huboCambios = false;
        foreach (var r in activos)
        {
            var vence = Calcular(r.FechaGeneracion, r.FechaVencimientoBase!.Value, ciclos);
            if (r.FechaVencimiento == vence) continue;
            r.FechaVencimiento = vence;
            huboCambios = true;
        }
        if (huboCambios) await db.SaveChangesAsync(ct);
    }
}
