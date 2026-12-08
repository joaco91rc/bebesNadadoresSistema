using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Turnera;

/// <summary>
/// El turno semanal sigue reservado, pero el alumno NO aparece en sus sesiones
/// anteriores (ni en la misma fecha) a una primera clase excepcional.
/// Después de esa primera clase, comienza a asistir a su horario habitual.
/// No modifica inscripciones históricas ni genera ausencias/recuperos falsos.
/// </summary>
public static class PrimeraClaseExcepcional
{
    public static async Task<IReadOnlyDictionary<Guid, DateOnly>> ObtenerFechasAsync(
        AppDbContext db,
        IEnumerable<Guid> inscripcionesIds,
        DateOnly fechaDesde,
        CancellationToken ct = default,
        bool bloquearPendientesSinFecha = false)
    {
        var ids = inscripcionesIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, DateOnly>();

        var ingresosPrevios = PrimeraClasePendiente.InscripcionesConIngresoPrevio(db);
        var reservas = await db.ReservasSesionesClase.AsNoTracking()
            .Where(x => ids.Contains(x.InscripcionId)
                && x.Tipo == TipoReservaSesion.InscripcionInicial
                && x.Estado == EstadoReservaSesion.Activa
                && x.SesionClase.Fecha >= fechaDesde
                && !ingresosPrevios.Contains(x.InscripcionId)
                && !db.Asistencias.Any(a => a.InscripcionId == x.InscripcionId
                    && a.BebeId == x.BebeId && a.SesionClaseId == x.SesionClaseId
                    && a.Estado == EstadoAsistencia.AusenteConAviso))
            .Select(x => new { x.InscripcionId, x.SesionClase.Fecha })
            .ToListAsync(ct);

        var fechas = reservas.GroupBy(x => x.InscripcionId)
            .ToDictionary(x => x.Key, x => x.Min(y => y.Fecha));
        if (bloquearPendientesSinFecha)
        {
            var pendientes = await PrimeraClasePendiente.Consultar(db)
                .Where(x => ids.Contains(x.InscripcionId))
                .Select(x => x.InscripcionId).Distinct().ToListAsync(ct);
            foreach (var id in pendientes)
                fechas[id] = DateOnly.MaxValue;
        }
        return fechas;
    }

    public static async Task<HashSet<Guid>> ObtenerInscripcionesConInicioAnteriorAsync(
        AppDbContext db, IEnumerable<Guid> inscripcionesIds, DateOnly fechaSesion,
        CancellationToken ct = default)
    {
        var ids = inscripcionesIds.Distinct().ToList();
        if (ids.Count == 0) return new HashSet<Guid>();
        var anteriores = await db.ReservasSesionesClase.AsNoTracking()
            .Where(x => ids.Contains(x.InscripcionId)
                && x.Tipo == TipoReservaSesion.InscripcionInicial
                && x.Estado == EstadoReservaSesion.Activa
                && x.SesionClase.Fecha < fechaSesion)
            .Select(x => x.InscripcionId).Distinct().ToListAsync(ct);
        // Un cambio administrativo de inscripción conserva el ingreso previo.
        // CambiarInscripcion cierra la inscripción anterior el día anterior al
        // inicio de la nueva. No usar la fecha nueva como un nuevo ingreso.
        // No se consideran inscripciones canceladas ni períodos con interrupción.
        var continuadas = await db.Inscripciones.AsNoTracking()
            .Where(actual => ids.Contains(actual.Id)
                && db.Inscripciones.Any(anterior =>
                    anterior.BebeId == actual.BebeId
                    && anterior.Id != actual.Id
                    && anterior.Estado == EstadoInscripcion.Finalizada
                    && anterior.FechaInicio < actual.FechaInicio
                    && anterior.FechaFin == actual.FechaInicio.AddDays(-1)))
            .Select(actual => actual.Id)
            .ToListAsync(ct);

        return anteriores.Concat(continuadas).ToHashSet();
    }

    public static bool TodaviaNoComenzo(
        IReadOnlyDictionary<Guid, DateOnly> fechas,
        Guid inscripcionId,
        DateOnly fechaSesion)
        => fechas.TryGetValue(inscripcionId, out var primeraClase)
           && fechaSesion <= primeraClase;
}
