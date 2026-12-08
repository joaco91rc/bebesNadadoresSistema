using BebesNadadores.Domain.Common;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Turnera;

public static class PrimeraClasePendiente
{
    // Un cambio de inscripción sin interrupción no es un nuevo ingreso si
    // el bebé ya asistía. No volver a bloquearlo por una primera clase de
    // la inscripción nueva, ni confundir un reingreso real con continuidad.
    public static IQueryable<Guid> InscripcionesConIngresoPrevio(AppDbContext db)
        => db.Inscripciones.AsNoTracking()
            .Where(actual => db.Inscripciones.Any(anterior =>
                    anterior.BebeId == actual.BebeId
                    && anterior.Id != actual.Id
                    && anterior.Estado == EstadoInscripcion.Finalizada
                    && anterior.FechaInicio < actual.FechaInicio
                    && anterior.FechaFin == actual.FechaInicio.AddDays(-1))
                && db.Asistencias.Any(a => a.BebeId == actual.BebeId
                    && a.Estado == EstadoAsistencia.Presente
                    && a.SesionClase.Fecha < actual.FechaInicio))
            .Select(actual => actual.Id);

    public static IQueryable<ReservaSesionClase> Consultar(AppDbContext db)
    {
        var hoy = FechaArgentina.Hoy;
        var ingresosPrevios = InscripcionesConIngresoPrevio(db);
        return db.ReservasSesionesClase.AsNoTracking().Where(r =>
            r.Tipo == TipoReservaSesion.InscripcionInicial && r.Estado == EstadoReservaSesion.Activa
            && r.Bebe.Estado == EstadoBebe.Activo && r.Inscripcion.Estado == EstadoInscripcion.Activa
            && (r.Inscripcion.FechaFin == null || r.Inscripcion.FechaFin >= hoy)
            && !ingresosPrevios.Contains(r.InscripcionId)
            && db.Asistencias.Any(a => a.InscripcionId == r.InscripcionId && a.BebeId == r.BebeId
                && a.SesionClaseId == r.SesionClaseId && a.Estado == EstadoAsistencia.AusenteConAviso)
            && !db.Asistencias.Any(a => a.InscripcionId == r.InscripcionId && a.Estado == EstadoAsistencia.Presente));
    }
}
