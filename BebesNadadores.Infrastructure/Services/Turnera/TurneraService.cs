using BebesNadadores.Application.CiclosLectivos.Dtos;
using BebesNadadores.Application.Turnera;
using BebesNadadores.Application.Turnera.Dtos;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Application.Configuracion;
using BebesNadadores.Infrastructure.Persistence;
using BebesNadadores.Infrastructure.Services.Recuperos;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Turnera;

public sealed class TurneraService(
    IDbContextFactory<AppDbContext> factory,
    GeneradorRecuperosClasesNoDictadas generadorRecuperos)
    : ITurneraService
{
    // =========================================================
    // TURNOS RECURRENTES
    // =========================================================

    public async Task<IReadOnlyList<TurnoDto>> ListarTurnosAsync(
        bool incluirBajas = false,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db
            .Turnos.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Profesores)
                .ThenInclude(x => x.Profesor)
            .AsQueryable();

        if (!incluirBajas)
        {
            query = query.Where(x => x.Estado != EstadoTurno.Baja);
        }

        var turnos = await query.ToListAsync(ct);

        return turnos
            .OrderBy(x => (int)x.DiaSemana)
            .ThenBy(x => x.HoraInicio)
            .Select(MapearTurno)
            .ToList();
    }

    public async Task<TurnoDto?> ObtenerTurnoAsync(Guid turnoId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var turno = await db
            .Turnos.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Profesores)
                .ThenInclude(x => x.Profesor)
            .FirstOrDefaultAsync(x => x.Id == turnoId, ct);

        if (turno is null) return null;
        var detalle = MapearTurno(turno);
        if (detalle.VigenteHasta is null && turno.CicloLectivoId is Guid cicloId)
        {
            var fin = await db.CiclosLectivos.AsNoTracking().Where(c => c.Id == cicloId)
                .Select(c => (DateOnly?)c.FechaFin).FirstOrDefaultAsync(ct);
            detalle = detalle with { VigenteHasta = fin };
        }
        return detalle;
    }

    public async Task<Guid> CrearTurnoAsync(CrearTurnoDto dto, CancellationToken ct = default)
    {
        ValidarDatosBasicos(dto);

        await using var db = await factory.CreateDbContextAsync(ct);

        // El alta y la continuidad de un turno son una sola operación.
        // Si falla alguna validación, no queda una versión vacía publicada.
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);

        // =========================================================
        // CICLO LECTIVO
        // =========================================================

        var ciclo =
            await db
                .CiclosLectivos.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == dto.CicloLectivoId, ct)
            ?? throw new InvalidOperationException("El ciclo lectivo seleccionado no existe.");

        if (ciclo.Estado == EstadoCicloLectivo.Cerrado)
        {
            throw new InvalidOperationException(
                "No se pueden agregar horarios a un ciclo lectivo cerrado."
            );
        }

        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;

        DateOnly vigenteDesde;
        DateOnly vigenteHasta;

        // =========================================================
        // DEFINIR VIGENCIA REAL
        // =========================================================

        if (ciclo.Estado == EstadoCicloLectivo.Borrador)
        {
            /*
             * En borrador el horario forma parte
             * de todo el ciclo lectivo.
             */
            vigenteDesde = ciclo.FechaInicio;

            vigenteHasta = ciclo.FechaFin;
        }
        else
        {
            /*
             * El ciclo ya está publicado.
             *
             * Respetamos la fecha "Aplicar desde"
             * elegida desde la configuración de grilla.
             */
            vigenteDesde = dto.VigenteDesde;

            vigenteHasta = dto.VigenteHasta ?? ciclo.FechaFin;

            /*
             * Un horario nuevo de un ciclo ya publicado
             * no puede crear clases retrospectivamente.
             */
            if (vigenteDesde < hoy)
            {
                throw new InvalidOperationException(
                    "En un ciclo ya publicado, un horario nuevo no puede comenzar en una fecha pasada."
                );
            }
        }

        // =========================================================
        // VALIDAR VIGENCIA CONTRA EL CICLO
        // =========================================================

        if (vigenteDesde < ciclo.FechaInicio)
        {
            throw new InvalidOperationException(
                $"El horario no puede comenzar antes del inicio del ciclo ({ciclo.FechaInicio:dd/MM/yyyy})."
            );
        }

        if (vigenteDesde > ciclo.FechaFin)
        {
            throw new InvalidOperationException(
                $"La fecha de inicio está fuera del ciclo lectivo."
            );
        }

        if (vigenteHasta > ciclo.FechaFin)
        {
            throw new InvalidOperationException(
                $"El horario no puede finalizar después del fin del ciclo ({ciclo.FechaFin:dd/MM/yyyy})."
            );
        }

        if (vigenteHasta < vigenteDesde)
        {
            throw new InvalidOperationException(
                "La fecha Hasta no puede ser anterior a la fecha Desde."
            );
        }

        // =========================================================
        // NIVEL
        // =========================================================

        var nivel = await ObtenerNivelAsync(db, dto.NivelId, ct);

        // =========================================================
        // PROFESORES
        // =========================================================

        ValidarProfesoresDto(dto.Profesores, nivel);

        var profesorIds = dto.Profesores.Select(x => x.ProfesorId).Distinct().ToList();

        await ValidarProfesoresExistentesAsync(db, profesorIds, ct);

        // =========================================================
        // VALIDAR SUPERPOSICIÓN
        // =========================================================

        await ValidarSuperposicionProfesoresAsync(
            db,
            turnoIdExcluir: null,
            dto.DiaSemana,
            dto.HoraInicio,
            dto.DuracionMinutos,
            vigenteDesde,
            vigenteHasta,
            profesorIds,
            ct
        );

        // =========================================================
        // CONTINUIDAD DE UNA VERSION ANTERIOR
        // =========================================================
        // Un turno creado con el mismo nombre, nivel, día, horario, duración,
        // sector y cupo, que comienza al día siguiente de otro del mismo ciclo,
        // es una continuación. No trasladamos alumnos entre turnos diferentes.
        // Si encontramos más de un antecedente, rechazamos la ambigüedad.
        var fechaAnterior = vigenteDesde.AddDays(-1);
        var sectorNormalizado = Normalizar(dto.Sector);
        var nombreNormalizado = dto.Nombre.Trim();
        var anteriores = await db.Turnos.AsNoTracking()
            .Where(x => x.CicloLectivoId == ciclo.Id
                && x.Estado == EstadoTurno.Activo
                && x.VigenteHasta == fechaAnterior
                && x.Nombre == nombreNormalizado
                && x.NivelId == dto.NivelId
                && x.DiaSemana == dto.DiaSemana
                && x.HoraInicio == dto.HoraInicio
                && x.DuracionMinutos == dto.DuracionMinutos
                && x.Cupo == dto.Cupo
                && x.Sector == sectorNormalizado)
            .Select(x => x.Id).ToListAsync(ct);

        if (anteriores.Count > 1)
            throw new InvalidOperationException(
                "Hay más de una versión anterior compatible. Revisá los horarios antes de crearlo.");

        var continuacionTurnoId = anteriores.Count == 1 ? anteriores[0] : (Guid?)null;
        var vinculosContinuidad = continuacionTurnoId.HasValue
            ? await db.InscripcionesTurnos.AsNoTracking()
                .Where(x => x.TurnoId == continuacionTurnoId.Value
                    && x.Inscripcion.Estado == EstadoInscripcion.Activa
                    && x.Inscripcion.Bebe.Estado == EstadoBebe.Activo
                    && x.Inscripcion.FechaInicio <= vigenteHasta
                    && (x.Inscripcion.FechaFin == null
                        || x.Inscripcion.FechaFin >= vigenteDesde))
                .Select(x => new { x.InscripcionId, x.EsPrincipal })
                .ToListAsync(ct)
            : null;
        var reservasContinuidad = continuacionTurnoId.HasValue
            ? await db.ReservasVacantesCiclo
                .Where(x => x.TurnoId == continuacionTurnoId.Value
                    && x.CicloLectivoId == ciclo.Id
                    && x.Estado != EstadoReservaVacanteCiclo.Cancelada)
                .ToListAsync(ct)
            : null;

        // Evitar un alta repetida de la MISMA versión al volver a guardar.
        if (continuacionTurnoId.HasValue && await db.Turnos.AnyAsync(x =>
                x.CicloLectivoId == ciclo.Id && x.Estado == EstadoTurno.Activo
                && x.Nombre == nombreNormalizado && x.NivelId == dto.NivelId
                && x.DiaSemana == dto.DiaSemana && x.HoraInicio == dto.HoraInicio
                && x.VigenteDesde == vigenteDesde, ct))
            throw new InvalidOperationException(
                "Ya existe la versión del horario desde esa fecha. Abrí el horario vigente en vez de crearlo nuevamente.");

        // =========================================================
        // CREAR TURNO
        // =========================================================

        var turno = new Turno
        {
            Id = Guid.NewGuid(),

            CicloLectivoId = ciclo.Id,

            Nombre = dto.Nombre.Trim(),

            DiaSemana = dto.DiaSemana,

            HoraInicio = dto.HoraInicio,

            DuracionMinutos = dto.DuracionMinutos,

            NivelId = dto.NivelId,

            Cupo = dto.Cupo,

            Sector = Normalizar(dto.Sector),

            VigenteDesde = vigenteDesde,

            VigenteHasta = vigenteHasta,

            Estado = EstadoTurno.Activo,
        };

        // =========================================================
        // PROFESORES DEL TURNO
        // =========================================================

        foreach (var profesor in dto.Profesores)
        {
            turno.Profesores.Add(
                new TurnoProfesor
                {
                    TurnoId = turno.Id,

                    ProfesorId = profesor.ProfesorId,

                    EsPrincipal = profesor.EsPrincipal,
                }
            );
        }

        db.Turnos.Add(turno);

        // Conservamos la asignación antigua para que se consulten las clases
        // anteriores. Sólo agregamos la misma inscripción a la versión nueva.
        if (vinculosContinuidad is not null)
        {
            foreach (var vinculo in vinculosContinuidad)
                db.InscripcionesTurnos.Add(new InscripcionTurno
                {
                    InscripcionId = vinculo.InscripcionId,
                    TurnoId = turno.Id,
                    EsPrincipal = vinculo.EsPrincipal
                });
        }
        if (reservasContinuidad is not null)
            foreach (var reserva in reservasContinuidad)
                reserva.TurnoId = turno.Id;

        await db.SaveChangesAsync(ct);

        // Generar las sesiones DENTRO de la misma transacción y del mismo
        // DbContext, de modo que se reviertan si falla la continuidad.
        if (ciclo.Estado == EstadoCicloLectivo.Publicado)
            await GenerarSesionesCicloInternoAsync(
                db, ciclo.Id, vigenteDesde, vigenteHasta, ct,
                soloTurnoId: turno.Id);

        await transaction.CommitAsync(ct);
        return turno.Id;
    }

    public async Task ActualizarTurnoAsync(
        Guid turnoId,
        ActualizarTurnoDto dto,
        CancellationToken ct = default
    )
    {
        ValidarDatosBasicos(dto);

        await using var db = await factory.CreateDbContextAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);

        var turno =
            await db.Turnos.Include(x => x.Profesores).FirstOrDefaultAsync(x => x.Id == turnoId, ct)
            ?? throw new InvalidOperationException("El turno indicado no existe.");

        // Una fecha "hasta" vacía en el editor no debe alargar accidentalmente
        // un turno versionado a otro ciclo lectivo.
        if (!dto.VigenteHasta.HasValue)
            dto.VigenteHasta = turno.VigenteHasta;
        if (turno.CicloLectivoId is Guid cicloId)
        {
            var finCiclo = await db.CiclosLectivos.AsNoTracking().Where(c => c.Id == cicloId).Select(c => (DateOnly?)c.FechaFin).FirstOrDefaultAsync(ct);
            if (finCiclo.HasValue)
            {
                if (dto.VigenteHasta.HasValue && dto.VigenteHasta > finCiclo)
                    throw new InvalidOperationException($"La vigencia del turno no puede superar el cierre del ciclo ({finCiclo:dd/MM/yyyy}).");
                dto.VigenteHasta ??= finCiclo;
                if (dto.AplicarDesde > dto.VigenteHasta.Value)
                    throw new InvalidOperationException("La fecha de aplicación no puede ser posterior al cierre del ciclo.");
            }
        }

        if (dto.AplicarDesde < turno.VigenteDesde)
        {
            throw new InvalidOperationException(
                $"Los cambios no pueden aplicarse antes del {turno.VigenteDesde:dd/MM/yyyy}."
            );
        }

        if (turno.VigenteHasta.HasValue && dto.AplicarDesde > turno.VigenteHasta.Value)
        {
            throw new InvalidOperationException(
                $"El horario seleccionado finalizó el {turno.VigenteHasta:dd/MM/yyyy}. No se puede aplicar un cambio desde {dto.AplicarDesde:dd/MM/yyyy}. Seleccioná el horario vigente en la grilla semanal."
            );
        }

        if (dto.Sector is null)
            dto.Sector = turno.Sector;

        // Sin un identificador de linaje persistente, programar dos versiones
        // simultáneamente implica que un alta nueva podría inscribirse en la vieja.
        // Para un cambio inmediato entre clases, cerrar la versión anterior hoy
        // (o al inicio del turno futuro) no cambia ninguna clase solicitada.
        // Si hay clases intermedias, no anticipar silenciosamente el cambio.
        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        var corteSeguro = turno.VigenteDesde > hoy ? turno.VigenteDesde : hoy;
        if (dto.AplicarDesde > corteSeguro)
        {
            var fechaSolicitada = dto.AplicarDesde;
            var hayClaseIntermedia = false;
            for (var fecha = corteSeguro; fecha < fechaSolicitada && fecha.DayNumber - corteSeguro.DayNumber < 7; fecha = fecha.AddDays(1))
            {
                if (ObtenerDiaSemana(fecha) == turno.DiaSemana || ObtenerDiaSemana(fecha) == dto.DiaSemana)
                {
                    hayClaseIntermedia = true;
                    break;
                }
            }
            hayClaseIntermedia |= await db.SesionesClase.AnyAsync(x => x.TurnoId == turnoId
                && x.Fecha >= corteSeguro && x.Fecha < fechaSolicitada, ct);
            if (hayClaseIntermedia)
                throw new InvalidOperationException("Hay clases entre hoy (o el inicio del ciclo) y la fecha elegida. Para no perder nuevas inscripciones, aplicá el cambio recurrente después de esas clases. Para un cambio puntual usá Editar clase.");
            dto.AplicarDesde = corteSeguro;
        }

        var nivel = await ObtenerNivelAsync(db, dto.NivelId, ct);

        ValidarProfesoresDto(dto.Profesores, nivel);

        var profesorIds = dto.Profesores.Select(x => x.ProfesorId).Distinct().ToList();

        await ValidarProfesoresExistentesAsync(db, profesorIds, ct);

        if (dto.Estado == EstadoTurno.Activo)
        {
            await ValidarSuperposicionProfesoresAsync(
                db,
                turnoId,
                dto.DiaSemana,
                dto.HoraInicio,
                dto.DuracionMinutos,
                dto.AplicarDesde,
                dto.VigenteHasta,
                profesorIds,
                ct
            );
        }

        // Un cambio de equipo no modifica el cupo contratado ni la fecha de la clase.
        // Conservar los IDs de las sesiones mantiene intactas todas sus referencias.
        var finAnterior = turno.VigenteHasta;
        if (!finAnterior.HasValue && turno.CicloLectivoId is Guid cicloAnteriorId)
            finAnterior = await db.CiclosLectivos.AsNoTracking()
                .Where(c => c.Id == cicloAnteriorId).Select(c => (DateOnly?)c.FechaFin)
                .FirstOrDefaultAsync(ct);

        var conservaHorario = turno.DiaSemana == dto.DiaSemana
            && turno.HoraInicio == dto.HoraInicio
            && turno.DuracionMinutos == dto.DuracionMinutos
            && turno.NivelId == dto.NivelId
            && turno.Cupo == dto.Cupo
            && turno.Sector == Normalizar(dto.Sector)
            // Cambiar la fecha de cierre no debe dejar alumnos sin turno.
            && turno.Estado == EstadoTurno.Activo && dto.Estado == EstadoTurno.Activo;

        var vinculos = await db.InscripcionesTurnos
            .Where(x => x.TurnoId == turnoId
                && x.Inscripcion.Estado != EstadoInscripcion.Cancelada
                && (x.Inscripcion.FechaFin == null || x.Inscripcion.FechaFin >= dto.AplicarDesde)
                && (finAnterior == null || x.Inscripcion.FechaInicio <= finAnterior))
            .ToListAsync(ct);
        var reservasCiclo = await db.ReservasVacantesCiclo
            .Where(x => x.TurnoId == turnoId && x.Estado != EstadoReservaVacanteCiclo.Cancelada)
            .ToListAsync(ct);
        var sesionesDesde = await db.SesionesClase.Include(x => x.Profesores)
            .Where(x => x.TurnoId == turnoId && x.Fecha >= dto.AplicarDesde)
            .ToListAsync(ct);
        var sesionIds = sesionesDesde.Select(x => x.Id).ToList();

        var horaActual = TimeOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-3)).DateTime);
        if (sesionesDesde.Any(x => x.Fecha < hoy
            || (x.Fecha == hoy && x.HoraInicio <= horaActual)
            || x.Estado == EstadoSesionClase.Finalizada
            || x.Profesores.Any(p => p.ControlConfirmado)))
            throw new InvalidOperationException("La fecha de aplicación incluye clases anteriores, finalizadas o con control docente confirmado. Elegí una fecha posterior.");

        if (!conservaHorario)
        {
            // Un cambio estructural requiere una reasignación explícita si hay cupos
            // o movimientos. No trasladar alumnos a otro nivel/día sin confirmación.
            if (vinculos.Count > 0 || reservasCiclo.Count > 0
                || sesionesDesde.Any(x => x.EsModificadaManualmente || x.Estado != EstadoSesionClase.Programada)
                || await db.Asistencias.AnyAsync(x => sesionIds.Contains(x.SesionClaseId), ct)
                || await db.ReservasSesionesClase.AnyAsync(x => sesionIds.Contains(x.SesionClaseId), ct)
                || await db.InvitacionesVacante.AnyAsync(x => sesionIds.Contains(x.SesionClaseId), ct)
                || await db.Recuperaciones.AnyAsync(x =>
                    (x.SesionOrigenId.HasValue && sesionIds.Contains(x.SesionOrigenId.Value))
                    || (x.SesionUsoId.HasValue && sesionIds.Contains(x.SesionUsoId.Value)), ct))
                throw new InvalidOperationException("El turno tiene alumnos, reservas o clases con movimientos. Podés cambiar los profesores manteniendo horario, nivel, cupo y vigencia. Para modificar esos datos primero revisá las asignaciones y reservas.");

            db.SesionesClase.RemoveRange(sesionesDesde);
        }
        else
        {
            foreach (var sesion in sesionesDesde.Where(x => !x.EsModificadaManualmente && x.Estado == EstadoSesionClase.Programada))
                await ValidarSuperposicionProfesoresSesionAsync(db, sesion.Id, sesion.Fecha,
                    sesion.HoraInicio, sesion.DuracionMinutos, profesorIds, ct);
        }

        // =========================================================
        // SI EL CAMBIO APLICA DESDE EL COMIENZO MISMO DEL TURNO
        // PODEMOS MODIFICAR LA VERSIÓN ACTUAL.
        // =========================================================

        if (dto.AplicarDesde == turno.VigenteDesde)
        {
            turno.Nombre = dto.Nombre.Trim();

            turno.DiaSemana = dto.DiaSemana;

            turno.HoraInicio = dto.HoraInicio;

            turno.DuracionMinutos = dto.DuracionMinutos;

            turno.NivelId = dto.NivelId;

            turno.Cupo = dto.Cupo;

            turno.Sector = Normalizar(dto.Sector);

            turno.VigenteHasta = dto.VigenteHasta;

            turno.Estado = dto.Estado;

            SincronizarProfesores(db, turno, dto.Profesores);
            if (conservaHorario)
                ActualizarEquipoSesiones(db, sesionesDesde, dto.Profesores);

            await db.SaveChangesAsync(ct);
            await CompletarSesionesActualizacionAsync(db, turno, dto.AplicarDesde, ct);
            await transaction.CommitAsync(ct);

            return;
        }

        // =========================================================
        // VERSIONADO
        // =========================================================
        //
        // Ej:
        //
        // viejo: 01/09 -> 31/10
        // nuevo: 01/11 -> ...
        //
        // Las sesiones históricas siguen apuntando al turno viejo.
        // =========================================================

        turno.VigenteHasta = dto.AplicarDesde.AddDays(-1);

        /*
         * La versión anterior sigue Activa como registro histórico.
         * Su VigenteHasta impide que vuelva a generar clases.
         */
        turno.Estado = EstadoTurno.Activo;

        var nuevaVersion = new Turno
        {
            Id = Guid.NewGuid(),

            // MUY IMPORTANTE:
            // la nueva versión sigue perteneciendo
            // al mismo ciclo lectivo.
            CicloLectivoId = turno.CicloLectivoId,

            Nombre = dto.Nombre.Trim(),

            DiaSemana = dto.DiaSemana,

            HoraInicio = dto.HoraInicio,

            DuracionMinutos = dto.DuracionMinutos,

            NivelId = dto.NivelId,

            Cupo = dto.Cupo,

            Sector = Normalizar(dto.Sector),

            VigenteDesde = dto.AplicarDesde,

            VigenteHasta = dto.VigenteHasta,

            Estado = dto.Estado,
        };

        foreach (var profesor in dto.Profesores)
        {
            nuevaVersion.Profesores.Add(
                new TurnoProfesor
                {
                    TurnoId = nuevaVersion.Id,

                    ProfesorId = profesor.ProfesorId,

                    EsPrincipal = profesor.EsPrincipal,
                }
            );
        }

        db.Turnos.Add(nuevaVersion);

        if (conservaHorario)
        {
            // La clave compuesta permite conservar el vínculo histórico y crear
            // el de continuidad sin crear otra inscripción ni otra cuota.
            foreach (var vinculo in vinculos)
            {
                db.InscripcionesTurnos.Add(new InscripcionTurno
                {
                    InscripcionId = vinculo.InscripcionId,
                    TurnoId = nuevaVersion.Id,
                    EsPrincipal = vinculo.EsPrincipal
                });
                // La versión histórica conserva su marca de principal.
            }
            foreach (var reserva in reservasCiclo)
                reserva.TurnoId = nuevaVersion.Id;

            // Todas las sesiones mantienen su identidad, inclusive las modificadas
            // puntualmente y las canceladas; estas conservan su equipo particular.
            foreach (var sesion in sesionesDesde)
                sesion.TurnoId = nuevaVersion.Id;
            ActualizarEquipoSesiones(db, sesionesDesde, dto.Profesores);
        }

        await db.SaveChangesAsync(ct);
        await CompletarSesionesActualizacionAsync(db, nuevaVersion, nuevaVersion.VigenteDesde, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task CompletarSesionesActualizacionAsync(AppDbContext db, Turno turno,
        DateOnly desde, CancellationToken ct)
    {
        if (turno.CicloLectivoId is not Guid cicloId || turno.Estado != EstadoTurno.Activo)
            return;
        var ciclo = await db.CiclosLectivos.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cicloId, ct);
        if (ciclo is null || ciclo.Estado != EstadoCicloLectivo.Publicado)
            return;
        var hasta = turno.VigenteHasta.HasValue && turno.VigenteHasta.Value < ciclo.FechaFin
            ? turno.VigenteHasta.Value : ciclo.FechaFin;
        if (desde <= hasta)
            await GenerarSesionesCicloInternoAsync(db, cicloId, desde, hasta, ct,
                soloTurnoId: turno.Id, generarRecuperos: false);
    }

    private static void ActualizarEquipoSesiones(AppDbContext db,
        IEnumerable<SesionClase> sesiones,
        IReadOnlyCollection<ProfesorTurnoInputDto> profesores)
    {
        foreach (var sesion in sesiones.Where(x => !x.EsModificadaManualmente
            && x.Estado == EstadoSesionClase.Programada))
        {
            var anteriores = sesion.Profesores.Select(x => x.ProfesorId).ToHashSet();
            SincronizarProfesoresSesion(db, sesion, profesores);
            // Son asignaciones recurrentes, no reemplazos puntuales.
            foreach (var profesor in sesion.Profesores.Where(x => !anteriores.Contains(x.ProfesorId)))
                profesor.EsReemplazo = false;
        }
    }

    private static void SincronizarProfesores(
        AppDbContext db,
        Turno turno,
        IReadOnlyCollection<ProfesorTurnoInputDto> profesores
    )
    {
        var nuevos = profesores.ToDictionary(x => x.ProfesorId);

        var eliminar = turno.Profesores.Where(x => !nuevos.ContainsKey(x.ProfesorId)).ToList();

        db.TurnosProfesores.RemoveRange(eliminar);

        foreach (var actual in turno.Profesores)
        {
            if (nuevos.TryGetValue(actual.ProfesorId, out var nuevo))
            {
                actual.EsPrincipal = nuevo.EsPrincipal;
            }
        }

        var actualesIds = turno.Profesores.Select(x => x.ProfesorId).ToHashSet();

        foreach (var nuevo in profesores)
        {
            if (actualesIds.Contains(nuevo.ProfesorId))
            {
                continue;
            }

            turno.Profesores.Add(
                new TurnoProfesor
                {
                    TurnoId = turno.Id,

                    ProfesorId = nuevo.ProfesorId,

                    EsPrincipal = nuevo.EsPrincipal,
                }
            );
        }
    }

    private static void ValidarDatosBasicos(ActualizarTurnoDto dto)
    {
        ValidarDatosBasicos(
            dto.Nombre,
            dto.HoraInicio,
            dto.DuracionMinutos,
            dto.Cupo,
            dto.Sector,
            dto.AplicarDesde,
            dto.VigenteHasta
        );
    }

    private static void ValidarDatosBasicos(
        string nombre,
        TimeOnly horaInicio,
        int duracionMinutos,
        int cupo,
        string? sector,
        DateOnly vigenteDesde,
        DateOnly? vigenteHasta
    )
    {
        if (string.IsNullOrWhiteSpace(nombre))
        {
            throw new InvalidOperationException("Debe ingresar el nombre del turno.");
        }

        if (nombre.Trim().Length > 150)
        {
            throw new InvalidOperationException(
                "El nombre del turno no puede superar los 150 caracteres."
            );
        }

        if (duracionMinutos <= 0 || duracionMinutos > 240)
        {
            throw new InvalidOperationException("La duración del turno no es válida.");
        }

        var horaFin = horaInicio.AddMinutes(duracionMinutos);

        if (horaFin <= horaInicio)
        {
            throw new InvalidOperationException("El turno no puede finalizar al día siguiente.");
        }

        if (cupo <= 0)
        {
            throw new InvalidOperationException("El cupo debe ser mayor a cero.");
        }

        if (vigenteHasta.HasValue && vigenteHasta.Value < vigenteDesde)
        {
            throw new InvalidOperationException(
                "La fecha Hasta no puede ser anterior a la fecha Desde."
            );
        }

        if (sector?.Length > 150)
        {
            throw new InvalidOperationException("El sector no puede superar los 150 caracteres.");
        }
    }

    public async Task CambiarEstadoTurnoAsync(
        Guid turnoId,
        EstadoTurno estado,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var turno =
            await db.Turnos.Include(x => x.Profesores).FirstOrDefaultAsync(x => x.Id == turnoId, ct)
            ?? throw new InvalidOperationException("El turno indicado no existe.");

        if (estado == EstadoTurno.Activo)
        {
            var profesorIds = turno.Profesores.Select(x => x.ProfesorId).ToList();

            await ValidarSuperposicionProfesoresAsync(
                db,
                turno.Id,
                turno.DiaSemana,
                turno.HoraInicio,
                turno.DuracionMinutos,
                turno.VigenteDesde,
                turno.VigenteHasta,
                profesorIds,
                ct
            );
        }

        turno.Estado = estado;

        await db.SaveChangesAsync(ct);
    }

    // =========================================================
    // QUITAR TURNO DE LA GRILLA SEMANAL
    // =========================================================

    public async Task QuitarTurnoDeGrillaAsync(
        Guid turnoId,
        DateOnly aplicarDesde,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var hoy = DateOnly.FromDateTime(DateTime.Today);

        // =========================================================
        // TURNO
        // =========================================================

        var turno =
            await db.Turnos.Include(x => x.Profesores).FirstOrDefaultAsync(x => x.Id == turnoId, ct)
            ?? throw new InvalidOperationException("El horario indicado no existe.");

        if (turno.Estado == EstadoTurno.Baja)
        {
            throw new InvalidOperationException("El horario ya se encuentra dado de baja.");
        }

        if (aplicarDesde < turno.VigenteDesde)
        {
            throw new InvalidOperationException(
                $"El horario comienza a tener vigencia el " + $"{turno.VigenteDesde:dd/MM/yyyy}."
            );
        }

        if (turno.VigenteHasta.HasValue && aplicarDesde > turno.VigenteHasta.Value)
        {
            throw new InvalidOperationException(
                "La fecha indicada está fuera de la vigencia del horario."
            );
        }

        // =========================================================
        // INSCRIPCIONES QUE TODAVÍA UTILIZAN EL TURNO
        // =========================================================
        //
        // No podemos quitar el horario si todavía existen bebés
        // que deberían asistir a partir de la fecha elegida.
        // Primero hay que reubicarlos.
        // =========================================================

        var inscripcionesActivas = await db
            .InscripcionesTurnos.AsNoTracking()
            .Where(x =>
                x.TurnoId == turnoId
                && x.Inscripcion.Estado != EstadoInscripcion.Cancelada
                && x.Inscripcion.Estado != EstadoInscripcion.Pausada
                && x.Inscripcion.FechaInicio <= aplicarDesde
                && (
                    !x.Inscripcion.FechaFin.HasValue || x.Inscripcion.FechaFin.Value >= aplicarDesde
                )
            )
            .Select(x => x.Inscripcion.BebeId)
            .Distinct()
            .CountAsync(ct);

        if (inscripcionesActivas > 0)
        {
            throw new InvalidOperationException(
                $"Este horario todavía tiene "
                    + $"{inscripcionesActivas} "
                    + $"{(inscripcionesActivas == 1 ? "bebé asignado" : "bebés asignados")}. "
                    + "Reubicá sus inscripciones antes de quitarlo de la grilla."
            );
        }

        // =========================================================
        // LISTA DE ESPERA ACTIVA PARA ESTE TURNO
        // =========================================================

        var solicitudesEsperaActivas = await db
            .ListaEspera.AsNoTracking()
            .AnyAsync(
                x =>
                    x.TurnoId == turnoId
                    && (
                        x.Estado == EstadoListaEspera.Activa
                        || x.Estado == EstadoListaEspera.Notificada
                    ),
                ct
            );

        if (solicitudesEsperaActivas)
        {
            throw new InvalidOperationException(
                "Este horario posee solicitudes activas en lista de espera. "
                    + "Revisalas antes de quitarlo de la grilla."
            );
        }

        // =========================================================
        // SESIONES DESDE LA FECHA DE BAJA
        // =========================================================

        var sesionesDesdeFecha = await db
            .SesionesClase.Where(x => x.TurnoId == turnoId && x.Fecha >= aplicarDesde)
            .ToListAsync(ct);

        if (sesionesDesdeFecha.Count > 0)
        {
            var sesionIds = sesionesDesdeFecha.Select(x => x.Id).ToList();

            // -----------------------------------------------------
            // ASISTENCIAS
            // -----------------------------------------------------

            var tieneAsistencias = await db
                .Asistencias.AsNoTracking()
                .AnyAsync(x => sesionIds.Contains(x.SesionClaseId), ct);

            // -----------------------------------------------------
            // INVITACIONES
            // -----------------------------------------------------

            var tieneInvitaciones = await db
                .InvitacionesVacante.AsNoTracking()
                .AnyAsync(x => sesionIds.Contains(x.SesionClaseId), ct);

            // -----------------------------------------------------
            // RECUPEROS
            // -----------------------------------------------------

            var tieneRecuperaciones = await db
                .Recuperaciones.AsNoTracking()
                .AnyAsync(
                    x =>
                        (x.SesionOrigenId.HasValue && sesionIds.Contains(x.SesionOrigenId.Value))
                        || (x.SesionUsoId.HasValue && sesionIds.Contains(x.SesionUsoId.Value)),
                    ct
                );

            if (tieneAsistencias || tieneInvitaciones || tieneRecuperaciones)
            {
                throw new InvalidOperationException(
                    "No se puede quitar el horario desde esa fecha porque "
                        + "existen clases con asistencia, invitaciones o recuperos asociados. "
                        + "Elegí una fecha posterior."
                );
            }

            /*
             * Las sesiones son futuras y todavía están limpias.
             * Las eliminamos porque el turno dejará de generarlas.
             */
            db.SesionesClase.RemoveRange(sesionesDesdeFecha);
        }

        // =========================================================
        // ¿TIENE HISTORIA?
        // =========================================================

        var tieneSesionesAnteriores = await db
            .SesionesClase.AsNoTracking()
            .AnyAsync(x => x.TurnoId == turnoId && x.Fecha < aplicarDesde, ct);

        var tieneInscripcionesHistoricas = await db
            .InscripcionesTurnos.AsNoTracking()
            .AnyAsync(x => x.TurnoId == turnoId, ct);

        var tieneListaEsperaHistorica = await db
            .ListaEspera.AsNoTracking()
            .AnyAsync(x => x.TurnoId == turnoId, ct);

        var tieneHistoria =
            tieneSesionesAnteriores || tieneInscripcionesHistoricas || tieneListaEsperaHistorica;

        // =========================================================
        // TURNO NUEVO SIN USO → BORRADO FÍSICO
        // =========================================================
        //
        // Esto sirve especialmente durante la configuración inicial
        // de la grilla.
        //
        // Si la administrativa creó mal un horario y todavía no
        // existen bebés ni actividad, realmente lo eliminamos.
        // =========================================================

        if (aplicarDesde <= hoy && !tieneHistoria)
        {
            if (turno.Profesores.Count > 0)
            {
                db.TurnosProfesores.RemoveRange(turno.Profesores);
            }

            db.Turnos.Remove(turno);

            await db.SaveChangesAsync(ct);

            await transaction.CommitAsync(ct);

            return;
        }

        // =========================================================
        // TURNO CON HISTORIA → TERMINAR VIGENCIA
        // =========================================================
        //
        // NO eliminamos el turno porque las clases anteriores deben
        // seguir pudiendo consultarse.
        // =========================================================

        if (aplicarDesde <= turno.VigenteDesde)
        {
            throw new InvalidOperationException(
                "Este horario ya posee información histórica y no puede eliminarse "
                    + "desde el comienzo de su vigencia. Elegí una fecha posterior."
            );
        }

        turno.VigenteHasta = aplicarDesde.AddDays(-1);

        /*
         * IMPORTANTE:
         *
         * permanece ACTIVO históricamente.
         *
         * La vigencia es la que determina hasta cuándo genera
         * clases. No necesitamos marcarlo Baja.
         */
        turno.Estado = EstadoTurno.Activo;

        await db.SaveChangesAsync(ct);

        await transaction.CommitAsync(ct);
    }

    // =========================================================
    // GENERACIÓN DE SESIONES
    // =========================================================

    public async Task<GeneracionSesionesDto> GenerarSesionesAsync(
        DateOnly desde,
        DateOnly hasta,
        CancellationToken ct = default
    )
    {
        // Se conserva por compatibilidad con ITurneraService.
        // Generación global/manual.
        return await GenerarSesionesInternoAsync(cicloLectivoId: null, desde, hasta, ct);
    }

    // =========================================================
    // GENERACIÓN DE SESIONES DE UN CICLO LECTIVO
    // =========================================================

    

    // =========================================================
    // GENERADOR INTERNO
    // =========================================================

    private async Task<GeneracionSesionesDto> GenerarSesionesInternoAsync(
        Guid? cicloLectivoId,
        DateOnly desde,
        DateOnly hasta,
        CancellationToken ct
    )
    {
        ValidarRango(desde, hasta);

        await using var db = await factory.CreateDbContextAsync(ct);

        // =====================================================
        // TURNOS
        // =====================================================

        var query = db
            .Turnos.AsNoTracking()
            .Include(x => x.Profesores)
            .Include(x => x.CicloLectivo)
            .Where(x =>
                x.Estado == EstadoTurno.Activo
                && x.VigenteDesde <= hasta
                && (x.VigenteHasta == null || x.VigenteHasta >= desde)
            );

        /*
         * Cuando la generación proviene de un ciclo lectivo
         * sólo debemos materializar clases pertenecientes
         * a ese ciclo.
         *
         * Esto evita mezclar horarios de distintos ciclos
         * que tengan fechas superpuestas.
         */
        if (cicloLectivoId.HasValue)
        {
            query = query.Where(x => x.CicloLectivoId == cicloLectivoId.Value);
        }

        var turnos = await query.ToListAsync(ct);

        if (turnos.Count == 0)
        {
            return new GeneracionSesionesDto(0, 0);
        }

        // =====================================================
        // SESIONES EXISTENTES
        // =====================================================

        var turnoIds = turnos.Select(x => x.Id).ToList();

        var existentes = await db
            .SesionesClase.AsNoTracking()
            .Where(x => turnoIds.Contains(x.TurnoId) && x.Fecha >= desde && x.Fecha <= hasta)
            .Select(x => new { x.TurnoId, x.Fecha })
            .ToListAsync(ct);

        var claves = existentes.Select(x => (x.TurnoId, x.Fecha)).ToHashSet();

        // =====================================================
        // DÍAS NO LABORABLES
        // =====================================================

        var diasNoLaborables = await db
            .DiasNoLaborables.AsNoTracking()
            .Where(x => x.Activo && x.Fecha >= desde && x.Fecha <= hasta)
            .ToListAsync(ct);

        var generadas = 0;

        var yaExistentes = 0;

        // =====================================================
        // GENERAR SESIONES
        // =====================================================

        foreach (var turno in turnos)
        {
            var inicio = turno.VigenteDesde > desde ? turno.VigenteDesde : desde;

            var fin =
                turno.VigenteHasta.HasValue && turno.VigenteHasta.Value < hasta
                    ? turno.VigenteHasta.Value
                    : hasta;

            for (var fecha = inicio; fecha <= fin; fecha = fecha.AddDays(1))
            {
                // -------------------------------------------------
                // DÍA DE SEMANA
                // -------------------------------------------------

                if (ObtenerDiaSemana(fecha) != turno.DiaSemana)
                {
                    continue;
                }

                // -------------------------------------------------
                // YA EXISTE
                // -------------------------------------------------

                if (claves.Contains((turno.Id, fecha)))
                {
                    yaExistentes++;

                    continue;
                }

                // -------------------------------------------------
                // FERIADO / CIERRE
                // -------------------------------------------------

                var cierre = diasNoLaborables
                    .Where(x => x.Fecha == fecha)
                    .FirstOrDefault(x => AfectaSesion(x, turno.HoraInicio, turno.DuracionMinutos));

                // -------------------------------------------------
                // CREAR SESIÓN
                // -------------------------------------------------

                var sesion = new SesionClase
                {
                    Id = Guid.NewGuid(),

                    TurnoId = turno.Id,

                    Fecha = fecha,

                    HoraInicio = turno.HoraInicio,

                    DuracionMinutos = turno.DuracionMinutos,

                    NivelId = turno.NivelId,

                    Cupo = turno.Cupo,

                    Sector = turno.Sector,

                    Estado = cierre is null
                        ? EstadoSesionClase.Programada
                        : EstadoSesionClase.Cancelada,

                    MotivoCancelacion = cierre is null ? null : cierre.Descripcion,

                    DiaNoLaborableId = cierre?.Id,
                };

                // -------------------------------------------------
                // PROFESORES
                // -------------------------------------------------

                foreach (var profesor in turno.Profesores)
                {
                    sesion.Profesores.Add(
                        new SesionClaseProfesor
                        {
                            SesionClaseId = sesion.Id,

                            ProfesorId = profesor.ProfesorId,

                            EsPrincipal = profesor.EsPrincipal,
                        }
                    );
                }

                db.SesionesClase.Add(sesion);

                claves.Add((turno.Id, fecha));

                generadas++;
            }
        }

        // =====================================================
        // GUARDAR SESIONES
        // =====================================================

        if (generadas > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        /*
         * Si ya llegó la fecha del feriado/cierre,
         * generamos los recuperos correspondientes.
         *
         * No generamos recuperos futuros antes de que
         * efectivamente llegue la clase perdida.
         */
        await generadorRecuperos.GenerarAsync(db, desde, hasta, ct);

        return new GeneracionSesionesDto(generadas, yaExistentes);
    }

    // =========================================================
    // AGENDA
    // =========================================================

    public async Task<IReadOnlyList<SesionClaseDto>> ObtenerAgendaAsync(
        DateOnly desde,
        DateOnly hasta,
        CancellationToken ct = default
    )
    {
        ValidarRango(desde, hasta);

        await using var db = await factory.CreateDbContextAsync(ct);

        var hoy = DateOnly.FromDateTime(DateTime.Today);

        var sesiones = await db
            .SesionesClase.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Turno)
            .Include(x => x.Profesores)
                .ThenInclude(x => x.Profesor)
            // Mostrar historial anterior, pero ocultar clases actuales/futuras
            // pertenecientes a turnos dados de baja.
            .Where(x => x.Fecha >= desde && x.Fecha <= hasta
                && (x.Fecha < hoy || x.Turno.Estado != EstadoTurno.Baja))
            .OrderBy(x => x.Fecha)
            .ThenBy(x => x.HoraInicio)
            .ToListAsync(ct);

        return await MapearSesionesAsync(db, sesiones, ct);
    }

    // =========================================================
    // DETALLE DE SESIÓN
    // =========================================================

    public async Task<IReadOnlyList<Guid>> BuscarSesionesAlumnoAsync(string nombre, IReadOnlyCollection<Guid> sesionesIds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nombre) || sesionesIds.Count == 0) return [];
        var texto = nombre.Trim().ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(ct);
        var ids = await db.Bebes.AsNoTracking().Where(b => (b.Nombre + " " + b.Apellido).ToLower().Contains(texto) || (b.Apellido + " " + b.Nombre).ToLower().Contains(texto)).Select(b => b.Id).ToListAsync(ct);
        if (ids.Count == 0) return [];
        var candidatos = await db.SesionesClase.AsNoTracking().Where(s => sesionesIds.Contains(s.Id) && (
            db.InscripcionesTurnos.Any(t => t.TurnoId == s.TurnoId && ids.Contains(t.Inscripcion.BebeId) && t.Inscripcion.FechaInicio <= s.Fecha && (t.Inscripcion.FechaFin == null || t.Inscripcion.FechaFin >= s.Fecha))
            || db.ReservasSesionesClase.Any(r => r.SesionClaseId == s.Id && r.Estado == EstadoReservaSesion.Activa && ids.Contains(r.BebeId))
            || db.Recuperaciones.Any(r => r.SesionUsoId == s.Id && ids.Contains(r.BebeId) && (r.Estado == EstadoRecuperacion.Reservada || r.Estado == EstadoRecuperacion.Utilizada))))
            .Select(s => s.Id).ToListAsync(ct);
        var resultado = new List<Guid>();
        foreach (var id in candidatos)
        {
            var clase = await ObtenerSesionAsync(id, ct);
            if (clase is not null && clase.Bebes.Any(b => ids.Contains(b.BebeId))) resultado.Add(id);
        }
        return resultado;
    }

    public async Task<IReadOnlyList<Guid>> BuscarTurnosAlumnoAsync(string nombre, IReadOnlyCollection<Guid> turnosIds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nombre) || turnosIds.Count == 0) return [];
        var texto = nombre.Trim().ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(ct);
        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        return await db.InscripcionesTurnos.AsNoTracking().Where(t => turnosIds.Contains(t.TurnoId) && t.Turno.Estado == EstadoTurno.Activo && (t.Turno.VigenteHasta == null || t.Turno.VigenteHasta >= hoy) && t.Inscripcion.Bebe.Estado == EstadoBebe.Activo && t.Inscripcion.Estado == EstadoInscripcion.Activa && (t.Inscripcion.FechaFin == null || t.Inscripcion.FechaFin >= hoy) && ((t.Inscripcion.Bebe.Nombre + " " + t.Inscripcion.Bebe.Apellido).ToLower().Contains(texto) || (t.Inscripcion.Bebe.Apellido + " " + t.Inscripcion.Bebe.Nombre).ToLower().Contains(texto)))
            .Select(t => t.TurnoId).Distinct().ToListAsync(ct);
    }

    public async Task<SesionClaseDetalleDto?> ObtenerSesionAsync(
        Guid sesionId,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var sesion = await db
            .SesionesClase.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Turno)
            .Include(x => x.Profesores)
                .ThenInclude(x => x.Profesor)
            .FirstOrDefaultAsync(x => x.Id == sesionId, ct);

        if (sesion is null)
            return null;

        // No incluir Inscripcion -> Turnos: esa navegación vuelve a Inscripcion
        // y EF Core rechaza ciclos en las consultas AsNoTracking().
        var inscripciones = await db
            .InscripcionesTurnos.AsNoTracking()
            .Include(x => x.Inscripcion)
            .Where(x => x.TurnoId == sesion.TurnoId)
            .ToListAsync(ct);

        // Obtener los días de todos los horarios habituales en una consulta
        // independiente, sin cargar un grafo circular de entidades.
        var inscripcionIds = inscripciones.Select(x => x.InscripcionId).Distinct().ToList();
        var horarios = await db.InscripcionesTurnos.AsNoTracking()
            .Where(x => inscripcionIds.Contains(x.InscripcionId))
            .Select(x => new { x.InscripcionId, x.Turno.DiaSemana })
            .ToListAsync(ct);

        var inicioPorInscripcion = inscripciones
            .GroupBy(x => x.InscripcionId)
            .ToDictionary(g => g.Key, g => g.First().Inscripcion.FechaInicio);

        var primeraFechaPorInscripcion = horarios
            .GroupBy(x => x.InscripcionId)
            .Where(g => inicioPorInscripcion.ContainsKey(g.Key))
            .ToDictionary(g => g.Key, g =>
            {
                var inicio = inicioPorInscripcion[g.Key];
                var diaInicio = (int)inicio.DayOfWeek;
                if (diaInicio == 0) diaInicio = 7;
                return g.Min(x => inicio.AddDays(
                    ((int)x.DiaSemana - diaInicio + 7) % 7));
            });

        var primerasExcepcionales = await PrimeraClaseExcepcional.ObtenerFechasAsync(
            db, inscripciones.Select(x => x.InscripcionId), sesion.Fecha, ct, bloquearPendientesSinFecha: true);

        var primerasAnteriores = await PrimeraClaseExcepcional.ObtenerInscripcionesConInicioAnteriorAsync(
            db, inscripcionIds, sesion.Fecha, ct);

        var reservasIniciales = await db
            .ReservasSesionesClase.AsNoTracking()
            .Where(x => x.SesionClaseId == sesion.Id && x.Estado == EstadoReservaSesion.Activa)
            .ToListAsync(ct);

        var recuperos = await db
            .Recuperaciones.AsNoTracking()
            .Where(x =>
                x.SesionUsoId == sesion.Id
                && (
                    x.Estado == EstadoRecuperacion.Reservada
                    || x.Estado == EstadoRecuperacion.Utilizada
                )
            )
            .ToListAsync(ct);

        var esperados = new Dictionary<Guid, (Guid InscripcionId, bool EsRecupero)>();
        var primeraClaseBebeIds = reservasIniciales
            .Where(x => x.Tipo == TipoReservaSesion.InscripcionInicial)
            .Select(x => x.BebeId).ToHashSet();

        foreach (var relacion in inscripciones)
        {
            if (PrimeraClaseExcepcional.TodaviaNoComenzo(
                    primerasExcepcionales, relacion.InscripcionId, sesion.Fecha)
                || !InscripcionValidaEnFecha(relacion.Inscripcion, sesion.Fecha))
            {
                continue;
            }

            esperados[relacion.Inscripcion.BebeId] = (relacion.InscripcionId, false);
        }

        // =========================================================
        // RESERVAS DE PRIMERA CLASE
        // =========================================================

        foreach (var reserva in reservasIniciales)
        {
            /*
             * Si ya aparece como alumno regular,
             * no lo duplicamos.
             */
            if (esperados.ContainsKey(reserva.BebeId))
            {
                continue;
            }

            esperados[reserva.BebeId] = (reserva.InscripcionId, false);
        }

        foreach (var recupero in recuperos)
        {
            if (!esperados.ContainsKey(recupero.BebeId))
            {
                esperados[recupero.BebeId] = (recupero.InscripcionId, true);
            }
        }

        var bebeIds = esperados.Keys.ToList();

        var bebes = await db
            .Bebes.AsNoTracking()
            .Where(x => bebeIds.Contains(x.Id) && (sesion.Fecha < BebesNadadores.Domain.Common.FechaArgentina.Hoy || x.Estado == EstadoBebe.Activo))
            .ToDictionaryAsync(x => x.Id, ct);

        var asistencias = await db
            .Asistencias.AsNoTracking()
            .Where(x => x.SesionClaseId == sesion.Id)
            .ToDictionaryAsync(x => x.BebeId, ct);

        var idsInscripcionesEsperadas = esperados.Values.Select(x => x.InscripcionId).Distinct().ToArray();
        var inscripcionesConOtraClaseRealizada = (await db.Asistencias.AsNoTracking()
            .Where(a => idsInscripcionesEsperadas.Contains(a.InscripcionId) && a.SesionClaseId != sesion.Id
                && a.Estado == EstadoAsistencia.Presente)
            .Select(a => a.InscripcionId).Distinct().ToListAsync(ct)).ToHashSet();
        var ingresosPrevios = (await PrimeraClasePendiente.InscripcionesConIngresoPrevio(db)
            .Where(id => idsInscripcionesEsperadas.Contains(id)).ToListAsync(ct)).ToHashSet();
        var detalleBebes = new List<BebeSesionDto>();

        foreach (var esperado in esperados)
        {
            if (!bebes.TryGetValue(esperado.Key, out var bebe))
            {
                continue;
            }

            asistencias.TryGetValue(bebe.Id, out var asistencia);

            detalleBebes.Add(
                new BebeSesionDto(
                    bebe.Id,
                    esperado.Value.InscripcionId,
                    $"{bebe.Nombre} {bebe.Apellido}",
                    asistencia?.Estado,
                    esperado.Value.EsRecupero,
                    !esperado.Value.EsRecupero && !ingresosPrevios.Contains(esperado.Value.InscripcionId)
                    && !inscripcionesConOtraClaseRealizada.Contains(esperado.Value.InscripcionId) && (
                        primeraClaseBebeIds.Contains(bebe.Id) ||
                        (!primerasAnteriores.Contains(esperado.Value.InscripcionId)
                            && primeraFechaPorInscripcion.TryGetValue(
                            esperado.Value.InscripcionId, out var primeraFecha)
                            && primeraFecha == sesion.Fecha))
                )
            );
        }

        detalleBebes = detalleBebes.OrderBy(x => x.NombreCompleto).ToList();

        var ocupacion = await CalculadoraCupoSesion.CalcularAsync(db, sesion, ct);

        var sesionDto = MapearSesion(sesion, ocupacion);

        return new SesionClaseDetalleDto(sesionDto, detalleBebes);
    }

    // =========================================================
    // CANCELAR UNA SESIÓN PARTICULAR
    // =========================================================

    public async Task CancelarSesionAsync(
        Guid sesionId,
        string motivo,
        bool generaRecupero = true,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(motivo))
        {
            throw new InvalidOperationException("Debe indicar el motivo de la cancelación.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var sesion =
            await db.SesionesClase.FirstOrDefaultAsync(x => x.Id == sesionId, ct)
            ?? throw new InvalidOperationException("La clase indicada no existe.");

        if (sesion.Estado == EstadoSesionClase.Finalizada)
        {
            throw new InvalidOperationException("No puede cancelar una clase finalizada.");
        }

        if (sesion.Estado == EstadoSesionClase.Cancelada)
        {
            throw new InvalidOperationException("La clase ya se encuentra cancelada.");
        }

        sesion.Estado = EstadoSesionClase.Cancelada;

        sesion.MotivoCancelacion = motivo.Trim();

        /*
         * Es una cancelación manual,
         * no asociada a un DíaNoLaborable.
         */
        sesion.DiaNoLaborableId = null;

        sesion.CancelacionGeneraRecupero = generaRecupero;

        /*
         * Quien había reservado un recupero para usarlo en esta
         * clase lo recupera para elegir otra.
         */
        await GeneradorRecuperosClasesNoDictadas.LiberarReservasEnSesionesAsync(
            db,
            [sesion.Id],
            ct);

        await db.SaveChangesAsync(ct);

        /*
         * Si la clase es de hoy o ya pasó, el recupero se genera
         * ahora. Si es futura, lo genera el job diario cuando
         * llegue el día.
         */
        if (generaRecupero)
        {
            await generadorRecuperos.GenerarAsync(
                db,
                sesion.Fecha,
                sesion.Fecha,
                ct);
        }
    }

    // =========================================================
    // REACTIVAR SESIÓN
    // =========================================================

    public async Task ReactivarSesionAsync(Guid sesionId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var sesion =
            await db.SesionesClase.FirstOrDefaultAsync(x => x.Id == sesionId, ct)
            ?? throw new InvalidOperationException("La clase indicada no existe.");

        if (sesion.Estado == EstadoSesionClase.Finalizada)
        {
            throw new InvalidOperationException("Una clase finalizada no puede reactivarse.");
        }

        var cierres = await db
            .DiasNoLaborables.AsNoTracking()
            .Where(x => x.Activo && x.Fecha == sesion.Fecha)
            .ToListAsync(ct);

        var cierre = cierres.FirstOrDefault(x =>
            AfectaSesion(x, sesion.HoraInicio, sesion.DuracionMinutos)
        );

        if (cierre is not null)
        {
            throw new InvalidOperationException(
                $"La clase no puede reactivarse porque está afectada por: {cierre.Descripcion}."
            );
        }

        /*
         * Si la clase vuelve a dictarse, los recuperos que generó
         * su cancelación dejan de corresponder. Si alguno ya se
         * usó, no se puede reactivar (igual que con los cierres).
         */
        var recuperosGenerados = await db
            .Recuperaciones.Where(x =>
                x.SesionOrigenId == sesion.Id
                && x.Tipo == TipoRecuperacion.ClaseNoDictada
                && x.Estado != EstadoRecuperacion.Anulada
            )
            .ToListAsync(ct);

        if (recuperosGenerados.Any(x => x.Estado == EstadoRecuperacion.Utilizada))
        {
            throw new InvalidOperationException(
                "La clase no puede reactivarse porque uno de los recuperos que generó ya fue utilizado."
            );
        }

        foreach (var recupero in recuperosGenerados)
        {
            recupero.Estado = EstadoRecuperacion.Anulada;
            recupero.SesionUsoId = null;
            recupero.UtilizadaUtc = null;
        }

        sesion.Estado = EstadoSesionClase.Programada;

        sesion.MotivoCancelacion = null;

        sesion.DiaNoLaborableId = null;

        sesion.CancelacionGeneraRecupero = false;

        await db.SaveChangesAsync(ct);
    }

    // =========================================================
    // FINALIZAR
    // =========================================================

    public async Task FinalizarSesionAsync(Guid sesionId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var sesion =
            await db.SesionesClase.FirstOrDefaultAsync(x => x.Id == sesionId, ct)
            ?? throw new InvalidOperationException("La clase indicada no existe.");

        if (sesion.Estado == EstadoSesionClase.Cancelada)
        {
            throw new InvalidOperationException("Una clase cancelada no puede finalizarse.");
        }

        sesion.Estado = EstadoSesionClase.Finalizada;

        await db.SaveChangesAsync(ct);
    }

    // =========================================================
    // CLASE ACTUAL
    // =========================================================

    public async Task<IReadOnlyList<SesionClaseDto>> ObtenerClasesEnCursoAsync(
        DateTime fechaHora,
        CancellationToken ct = default
    )
    {
        var fecha = DateOnly.FromDateTime(fechaHora);
        var hoy = DateOnly.FromDateTime(DateTime.Today);

        var hora = TimeOnly.FromDateTime(fechaHora);

        await using var db = await factory.CreateDbContextAsync(ct);

        var sesionesDelDia = await db
            .SesionesClase.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Turno)
                .ThenInclude(x => x.Profesores)
                    .ThenInclude(x => x.Profesor)
            .Where(x => x.Fecha == fecha && x.Estado == EstadoSesionClase.Programada
                && (x.Fecha < hoy || x.Turno.Estado != EstadoTurno.Baja))
            .ToListAsync(ct);

        /*
         * Filtramos en memoria porque HoraFin es
         * una propiedad calculada y no se persiste.
         */
        var enCurso = sesionesDelDia
            .Where(x => x.HoraInicio <= hora && x.HoraFin > hora)
            .OrderBy(x => x.HoraInicio)
            .ToList();

        return await MapearSesionesAsync(db, enCurso, ct);
    }

    // =========================================================
    // MAPEO SESIONES CON CUPO REAL
    // =========================================================

    private static async Task<IReadOnlyList<SesionClaseDto>> MapearSesionesAsync(
        AppDbContext db,
        IReadOnlyCollection<SesionClase> sesiones,
        CancellationToken ct
    )
    {
        if (sesiones.Count == 0)
            return [];

        /*
         * Misma cuenta que Recuperos y el alta de bebé
         * (ver CalculadoraCupoSesion).
         */
        var ocupacion = await CalculadoraCupoSesion.CalcularAsync(db, sesiones, ct);

        return sesiones
            .Select(x => MapearSesion(x, ocupacion[x.Id]))
            .ToList();
    }

    private static TurnoDto MapearTurno(Turno turno)
    {
        return new TurnoDto(
            turno.Id,
            turno.Nombre,
            turno.DiaSemana,
            turno.HoraInicio,
            turno.DuracionMinutos,
            turno.HoraFin,
            turno.NivelId,
            turno.Nivel.Nombre,
            turno.Cupo,
            turno.Sector,
            turno.VigenteDesde,
            turno.VigenteHasta,
            turno.Estado,
            turno
                .Profesores.OrderByDescending(x => x.EsPrincipal)
                .ThenBy(x => x.Profesor.Apellido)
                .Select(x => new ProfesorTurnoDto(
                    x.ProfesorId,
                    $"{x.Profesor.Nombre} {x.Profesor.Apellido}".Trim(),
                    x.EsPrincipal
                ))
                .ToList()
        );
    }

    private static SesionClaseDto MapearSesion(SesionClase sesion, OcupacionSesion ocupacion)
    {
        return MapearSesion(
            sesion,
            ocupacion.Esperados,
            ocupacion.Libres);
    }

    private static SesionClaseDto MapearSesion(SesionClase sesion, int inscriptos, int disponibles)
    {
        return new SesionClaseDto(
            sesion.Id,
            sesion.TurnoId,
            sesion.Turno.Nombre,
            sesion.Fecha,
            sesion.HoraInicio,
            sesion.DuracionMinutos,
            sesion.HoraFin,
            sesion.NivelId,
            sesion.Nivel.Nombre,
            sesion.Cupo,
            inscriptos,
            disponibles,
            sesion.Sector,
            sesion.Estado,
            sesion.MotivoCancelacion,
            sesion.DiaNoLaborableId,
            sesion
                .Profesores.OrderByDescending(x => x.EsPrincipal)
                .ThenBy(x => x.Profesor.Apellido)
                .Select(x => new ProfesorTurnoDto(
                    x.ProfesorId,
                    $"{x.Profesor.Nombre} {x.Profesor.Apellido}".Trim(),
                    x.EsPrincipal
                ))
                .ToList()
        );
    }

    // =========================================================
    // EDITAR UNA CLASE PUNTUAL
    // =========================================================

    public async Task ActualizarSesionClaseAsync(
        Guid sesionId,
        ActualizarSesionClaseDto dto,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var sesion =
            await db
                .SesionesClase.Include(x => x.Nivel)
                .Include(x => x.Profesores)
                .FirstOrDefaultAsync(x => x.Id == sesionId, ct)
            ?? throw new InvalidOperationException("La clase indicada no existe.");

        if (sesion.Estado != EstadoSesionClase.Programada)
        {
            throw new InvalidOperationException(
                "Sólo se pueden modificar profesores de una clase programada."
            );
        }

        // =====================================================
        // VALIDAR PROFESORES SEGÚN NIVEL
        // =====================================================

        ValidarProfesoresDto(dto.Profesores, sesion.Nivel);

        var profesorIds = dto.Profesores.Select(x => x.ProfesorId).Distinct().ToList();

        await ValidarProfesoresExistentesAsync(db, profesorIds, ct);

        // =====================================================
        // VALIDAR QUE NO ESTÉN EN OTRA CLASE A ESA HORA
        // =====================================================

        await ValidarSuperposicionProfesoresSesionAsync(
            db,
            sesion.Id,
            sesion.Fecha,
            sesion.HoraInicio,
            sesion.DuracionMinutos,
            profesorIds,
            ct
        );

        // =====================================================
        // SINCRONIZAR
        // =====================================================

        SincronizarProfesoresSesion(db, sesion, dto.Profesores);

        /*
         * Marca esta sesión como una excepción.
         * Un cambio futuro de la grilla recurrente
         * no debe sobreescribirla.
         */
        sesion.EsModificadaManualmente = true;

        await db.SaveChangesAsync(ct);
    }

    // =========================================================
    // VALIDACIONES
    // =========================================================

    private static void ValidarDatosBasicos(CrearTurnoDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Nombre))
        {
            throw new InvalidOperationException("Debe ingresar el nombre del turno.");
        }

        if (dto.Nombre.Trim().Length > 150)
        {
            throw new InvalidOperationException(
                "El nombre del turno no puede superar los 150 caracteres."
            );
        }

        if (dto.DuracionMinutos <= 0)
        {
            throw new InvalidOperationException("La duración debe ser mayor a cero.");
        }

        if (dto.DuracionMinutos > 240)
        {
            throw new InvalidOperationException("La duración del turno no es válida.");
        }

        /*
         * Evita clases que atraviesen medianoche.
         */
        if (dto.HoraInicio.AddMinutes(dto.DuracionMinutos) <= dto.HoraInicio)
        {
            throw new InvalidOperationException("El turno no puede finalizar al día siguiente.");
        }

        if (dto.Cupo <= 0)
        {
            throw new InvalidOperationException("El cupo debe ser mayor a cero.");
        }

        if (dto.VigenteHasta.HasValue && dto.VigenteHasta.Value < dto.VigenteDesde)
        {
            throw new InvalidOperationException("La vigencia Hasta no puede ser anterior a Desde.");
        }

        if (dto.Sector?.Length > 100)
        {
            throw new InvalidOperationException("El sector no puede superar los 100 caracteres.");
        }
    }

    private static async Task<Nivel> ObtenerNivelAsync(
        AppDbContext db,
        Guid nivelId,
        CancellationToken ct
    )
    {
        var nivel = await db
            .Niveles.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == nivelId && x.Activo, ct);

        return nivel
            ?? throw new InvalidOperationException(
                "El nivel seleccionado no existe o está inactivo."
            );
    }

    private static void ValidarProfesoresDto(
        IReadOnlyCollection<ProfesorTurnoInputDto> profesores,
        Nivel nivel
    )
    {
        var cantidad = profesores.Select(x => x.ProfesorId).Distinct().Count();

        if (cantidad < nivel.ProfesoresMinimos)
        {
            throw new InvalidOperationException(
                $"El nivel requiere al menos {nivel.ProfesoresMinimos} profesor/es."
            );
        }

        if (cantidad > nivel.ProfesoresMaximos)
        {
            throw new InvalidOperationException(
                $"El nivel admite como máximo {nivel.ProfesoresMaximos} profesor/es."
            );
        }

        if (profesores.Count != cantidad)
        {
            throw new InvalidOperationException(
                "No puede asignar el mismo profesor más de una vez."
            );
        }

        var principales = profesores.Count(x => x.EsPrincipal);

        if (principales != 1)
        {
            throw new InvalidOperationException("Debe existir exactamente un profesor principal.");
        }
    }

    private static async Task ValidarProfesoresExistentesAsync(
        AppDbContext db,
        IReadOnlyCollection<Guid> profesorIds,
        CancellationToken ct
    )
    {
        var cantidad = await db
            .Profesores.AsNoTracking()
            .CountAsync(x => profesorIds.Contains(x.Id) && x.Activo, ct);

        if (cantidad != profesorIds.Count)
        {
            throw new InvalidOperationException(
                "Uno o más profesores no existen o están inactivos."
            );
        }
    }

    private static async Task ValidarSuperposicionProfesoresAsync(
        AppDbContext db,
        Guid? turnoIdExcluir,
        DiaSemana diaSemana,
        TimeOnly horaInicio,
        int duracionMinutos,
        DateOnly vigenteDesde,
        DateOnly? vigenteHasta,
        IReadOnlyCollection<Guid> profesorIds,
        CancellationToken ct
    )
    {
        if (profesorIds.Count == 0)
            return;

        var candidatos = await db
            .Turnos.AsNoTracking()
            .Include(x => x.CicloLectivo)
            .Include(x => x.Profesores)
            .Where(x =>
                x.Estado == EstadoTurno.Activo
                && x.DiaSemana == diaSemana
                && x.Profesores.Any(p => profesorIds.Contains(p.ProfesorId))
            )
            .ToListAsync(ct);

        if (turnoIdExcluir.HasValue)
        {
            candidatos = candidatos.Where(x => x.Id != turnoIdExcluir.Value).ToList();
        }

        var horaFin = horaInicio.AddMinutes(duracionMinutos);

        foreach (var existente in candidatos)
        {
            var hastaExistente = existente.VigenteHasta;
            if (existente.CicloLectivo is { } ciclo && (!hastaExistente.HasValue || hastaExistente > ciclo.FechaFin))
                hastaExistente = ciclo.FechaFin;
            if (
                !PeriodosSeSuperponen(
                    vigenteDesde,
                    vigenteHasta,
                    existente.VigenteDesde,
                    hastaExistente,
                    diaSemana
                )
            )
            {
                continue;
            }

            if (!HorariosSeSuperponen(horaInicio, horaFin, existente.HoraInicio, existente.HoraFin))
            {
                continue;
            }

            var profesoresConflicto = existente
                .Profesores.Where(x => profesorIds.Contains(x.ProfesorId))
                .Select(x => x.ProfesorId)
                .ToList();

            if (profesoresConflicto.Count > 0)
            {
                var nombres = await db.Profesores.AsNoTracking().Where(p => profesoresConflicto.Contains(p.Id))
                    .Select(p => p.Nombre + " " + p.Apellido).ToListAsync(ct);
                throw new InvalidOperationException(
                    $"Profesor(es) {string.Join(", ", nombres)}: superposición con «{existente.Nombre}» ({existente.DiaSemana} {existente.HoraInicio:HH:mm}–{existente.HoraFin:HH:mm}), vigente {existente.VigenteDesde:dd/MM/yyyy} a {existente.VigenteHasta?.ToString("dd/MM/yyyy") ?? "sin fecha fin"}."
                );
            }
        }
    }

    private static bool PeriodosSeSuperponen(
        DateOnly inicio1,
        DateOnly? fin1,
        DateOnly inicio2,
        DateOnly? fin2,
        DiaSemana diaSemana
    )
    {
        var desde = inicio1 > inicio2 ? inicio1 : inicio2;
        var final1 = fin1 ?? DateOnly.MaxValue;
        var final2 = fin2 ?? DateOnly.MaxValue;
        var hasta = final1 < final2 ? final1 : final2;
        if (desde > hasta) return false;
        var dia = (int)desde.DayOfWeek;
        if (dia == 0) dia = 7;
        var diasHastaClase = ((int)diaSemana - dia + 7) % 7;
        return hasta.DayNumber - desde.DayNumber >= diasHastaClase;
    }

    private static bool HorariosSeSuperponen(
        TimeOnly inicio1,
        TimeOnly fin1,
        TimeOnly inicio2,
        TimeOnly fin2
    )
    {
        return inicio1 < fin2 && inicio2 < fin1;
    }

    private static bool InscripcionValidaEnFecha(Inscripcion inscripcion, DateOnly fecha)
    {
        if (inscripcion.Estado is EstadoInscripcion.Cancelada or EstadoInscripcion.Pausada)
        {
            return false;
        }

        if (inscripcion.FechaInicio > fecha)
        {
            return false;
        }

        if (inscripcion.FechaFin.HasValue && inscripcion.FechaFin.Value < fecha)
        {
            return false;
        }

        return true;
    }

    private static bool AfectaSesion(DiaNoLaborable dia, TimeOnly horaInicio, int duracion)
    {
        if (dia.TodoElDia)
            return true;

        if (!dia.HoraDesde.HasValue || !dia.HoraHasta.HasValue)
        {
            return false;
        }

        var horaFin = horaInicio.AddMinutes(duracion);

        return horaInicio < dia.HoraHasta.Value && dia.HoraDesde.Value < horaFin;
    }

    private static DiaSemana ObtenerDiaSemana(DateOnly fecha)
    {
        return fecha.DayOfWeek switch
        {
            DayOfWeek.Monday => DiaSemana.Lunes,

            DayOfWeek.Tuesday => DiaSemana.Martes,

            DayOfWeek.Wednesday => DiaSemana.Miercoles,

            DayOfWeek.Thursday => DiaSemana.Jueves,

            DayOfWeek.Friday => DiaSemana.Viernes,

            DayOfWeek.Saturday => DiaSemana.Sabado,

            DayOfWeek.Sunday => DiaSemana.Domingo,

            _ => throw new ArgumentOutOfRangeException(),
        };
    }

    private static void ValidarRango(DateOnly desde, DateOnly hasta)
    {
        if (hasta < desde)
        {
            throw new InvalidOperationException("La fecha Hasta no puede ser anterior a Desde.");
        }

        if (hasta.DayNumber - desde.DayNumber > 366)
        {
            throw new InvalidOperationException("No puede consultar más de un año por vez.");
        }
    }

    private static string? Normalizar(string? valor)
    {
        return string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
    }

    public async Task<IReadOnlyList<NivelTurneraDto>> ListarNivelesAsync(
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db
            .Niveles.AsNoTracking()
            .Where(x => x.Activo)
            .OrderBy(x => x.Orden)
            .ThenBy(x => x.Nombre)
            .Select(x => new NivelTurneraDto(
                x.Id,
                x.Nombre,
                x.DuracionMinutos,
                x.CupoPredeterminado,
                x.ProfesoresMinimos,
                x.ProfesoresMaximos
            ))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ProfesorDisponibleDto>> ListarProfesoresAsync(
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db
            .Profesores.AsNoTracking()
            .Where(x => x.Activo)
            .OrderBy(x => x.Apellido)
            .ThenBy(x => x.Nombre)
            .Select(x => new ProfesorDisponibleDto(x.Id, (x.Nombre + " " + x.Apellido).Trim()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TurnoDto>> ListarTurnosCicloAsync(
        Guid cicloLectivoId,
        bool incluirBajas = false,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db
            .Turnos.AsNoTracking()
            .Include(x => x.Nivel)
            .Include(x => x.Profesores)
                .ThenInclude(x => x.Profesor)
            .Where(x => x.CicloLectivoId == cicloLectivoId)
            .AsQueryable();

        if (!incluirBajas)
        {
            query = query.Where(x => x.Estado != EstadoTurno.Baja);
        }

        var turnos = await query.ToListAsync(ct);

        return turnos
            .OrderBy(x => (int)x.DiaSemana)
            .ThenBy(x => x.HoraInicio)
            .Select(MapearTurno)
            .ToList();
    }

    public async Task<PublicarCicloLectivoResultadoDto> PublicarCicloLectivoAsync(
        Guid cicloLectivoId,
        CancellationToken ct = default
    )
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var ciclo =
            await db.CiclosLectivos.FirstOrDefaultAsync(x => x.Id == cicloLectivoId, ct)
            ?? throw new InvalidOperationException("El ciclo lectivo indicado no existe.");

        if (ciclo.Estado == EstadoCicloLectivo.Cerrado)
        {
            throw new InvalidOperationException("El ciclo lectivo está cerrado.");
        }

        var cantidadTurnos = await db.Turnos.CountAsync(
            x => x.CicloLectivoId == ciclo.Id && x.Estado == EstadoTurno.Activo,
            ct
        );

        if (cantidadTurnos == 0)
        {
            throw new InvalidOperationException("No hay horarios configurados para publicar.");
        }

        /*
         * Genera todas las clases del ciclo.
         *
         * GenerarSesionesAsync ya evita duplicados,
         * por lo que si alguna sesión ya existe
         * simplemente no vuelve a crearla.
         */
      var generacion =
    await GenerarSesionesCicloAsync(
        ciclo.Id,
        ciclo.FechaInicio,
        ciclo.FechaFin,
        ct);

        ciclo.Estado = EstadoCicloLectivo.Publicado;

        /*
         * Conservamos la fecha de la primera publicación.
         */
        ciclo.FechaPublicacionUtc ??= DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);

        return new PublicarCicloLectivoResultadoDto(
            cantidadTurnos,
            generacion.Generadas,
            generacion.YaExistentes
        );
    }

    public async Task<GeneracionSesionesDto>
    GenerarSesionesFaltantesCicloAsync(
        Guid cicloLectivoId,
        CancellationToken ct = default)
{
    await using var db =
        await factory.CreateDbContextAsync(ct);

    var ciclo =
        await db.CiclosLectivos
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == cicloLectivoId,
                ct)
        ?? throw new InvalidOperationException(
            "El ciclo lectivo indicado no existe.");

    if (ciclo.Estado == EstadoCicloLectivo.Cerrado)
    {
        throw new InvalidOperationException(
            "No se pueden generar sesiones de un ciclo cerrado.");
    }

    return await GenerarSesionesCicloAsync(
        ciclo.Id,
        ciclo.FechaInicio,
        ciclo.FechaFin,
        ct);
}

private async Task<GeneracionSesionesDto>
    GenerarSesionesCicloAsync(
        Guid cicloLectivoId,
        DateOnly desde,
        DateOnly hasta,
        CancellationToken ct = default)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    return await GenerarSesionesCicloInternoAsync(db, cicloLectivoId, desde, hasta, ct);
}

private async Task<GeneracionSesionesDto> GenerarSesionesCicloInternoAsync(
    AppDbContext db, Guid cicloLectivoId, DateOnly desde, DateOnly hasta,
    CancellationToken ct, Guid? soloTurnoId = null, bool generarRecuperos = true)
{
    ValidarRango(desde, hasta);

    var turnos =
        await db.Turnos
            .AsNoTracking()
            .Include(x => x.Profesores)
            .Where(x =>
                x.CicloLectivoId == cicloLectivoId
                && (!soloTurnoId.HasValue || x.Id == soloTurnoId.Value)
                &&
                x.Estado == EstadoTurno.Activo
                &&
                x.VigenteDesde <= hasta
                &&
                (
                    x.VigenteHasta == null
                    ||
                    x.VigenteHasta >= desde
                ))
            .ToListAsync(ct);

    if (turnos.Count == 0)
    {
        return new GeneracionSesionesDto(
            0,
            0);
    }

    var turnoIds =
        turnos
            .Select(x => x.Id)
            .ToList();

    var existentes =
        await db.SesionesClase
            .AsNoTracking()
            .Where(x =>
                turnoIds.Contains(x.TurnoId)
                &&
                x.Fecha >= desde
                &&
                x.Fecha <= hasta)
            .Select(x => new
            {
                x.TurnoId,
                x.Fecha
            })
            .ToListAsync(ct);

    var claves =
        existentes
            .Select(x =>
                (x.TurnoId, x.Fecha))
            .ToHashSet();

    var diasNoLaborables =
        await db.DiasNoLaborables
            .AsNoTracking()
            .Where(x =>
                x.Activo
                &&
                x.Fecha >= desde
                &&
                x.Fecha <= hasta)
            .ToListAsync(ct);

    var generadas = 0;
    var yaExistentes = 0;

    foreach (var turno in turnos)
    {
        var inicio =
            turno.VigenteDesde > desde
                ? turno.VigenteDesde
                : desde;

        var fin =
            turno.VigenteHasta.HasValue &&
            turno.VigenteHasta.Value < hasta
                ? turno.VigenteHasta.Value
                : hasta;

        for (
            var fecha = inicio;
            fecha <= fin;
            fecha = fecha.AddDays(1))
        {
            if (ObtenerDiaSemana(fecha) !=
                turno.DiaSemana)
            {
                continue;
            }

            if (claves.Contains(
                (turno.Id, fecha)))
            {
                yaExistentes++;

                continue;
            }

            var cierre =
                diasNoLaborables
                    .Where(x =>
                        x.Fecha == fecha)
                    .FirstOrDefault(x =>
                        AfectaSesion(
                            x,
                            turno.HoraInicio,
                            turno.DuracionMinutos));

            var sesion =
                new SesionClase
                {
                    Id = Guid.NewGuid(),

                    TurnoId =
                        turno.Id,

                    Fecha =
                        fecha,

                    HoraInicio =
                        turno.HoraInicio,

                    DuracionMinutos =
                        turno.DuracionMinutos,

                    NivelId =
                        turno.NivelId,

                    Cupo =
                        turno.Cupo,

                    Sector =
                        turno.Sector,

                    Estado =
                        cierre is null
                            ? EstadoSesionClase.Programada
                            : EstadoSesionClase.Cancelada,

                    MotivoCancelacion =
                        cierre is null
                            ? null
                            : cierre.Descripcion,

                    DiaNoLaborableId =
                        cierre?.Id
                };

            foreach (var profesor in
                turno.Profesores)
            {
                sesion.Profesores.Add(
                    new SesionClaseProfesor
                    {
                        SesionClaseId =
                            sesion.Id,

                        ProfesorId =
                            profesor.ProfesorId,

                        EsPrincipal =
                            profesor.EsPrincipal
                    });
            }

            db.SesionesClase.Add(
                sesion);

            claves.Add(
                (turno.Id, fecha));

            generadas++;
        }
    }

    if (generadas > 0)
    {
        await db.SaveChangesAsync(ct);
    }

    if (generarRecuperos)
        await generadorRecuperos.GenerarAsync(db, desde, hasta, ct);

    return new GeneracionSesionesDto(
        generadas,
        yaExistentes);
}

    private static void SincronizarProfesoresSesion(
        AppDbContext db,
        SesionClase sesion,
        IReadOnlyCollection<ProfesorTurnoInputDto> profesores
    )
    {
        var nuevos = profesores.ToDictionary(x => x.ProfesorId);

        var actuales = sesion.Profesores.ToList();

        foreach (var actual in actuales)
        {
            if (!nuevos.TryGetValue(actual.ProfesorId, out var nuevo))
            {
                db.SesionesClaseProfesores.Remove(actual);

                continue;
            }

            actual.EsPrincipal = nuevo.EsPrincipal;
        }

        var actualesIds = actuales.Select(x => x.ProfesorId).ToHashSet();

        foreach (var nuevo in profesores)
        {
            if (actualesIds.Contains(nuevo.ProfesorId))
            {
                continue;
            }

            sesion.Profesores.Add(
                new SesionClaseProfesor
                {
                    SesionClaseId = sesion.Id,

                    ProfesorId = nuevo.ProfesorId,

                    EsPrincipal = nuevo.EsPrincipal,

                    EsReemplazo = true,

                    ControlConfirmado = false,

                    DictoClase = false,
                }
            );
        }
    }

    private static async Task ValidarSuperposicionProfesoresSesionAsync(
        AppDbContext db,
        Guid sesionIdExcluir,
        DateOnly fecha,
        TimeOnly horaInicio,
        int duracionMinutos,
        IReadOnlyCollection<Guid> profesorIds,
        CancellationToken ct
    )
    {
        if (profesorIds.Count == 0)
            return;

        var sesiones = await db
            .SesionesClase.AsNoTracking()
            .Include(x => x.Profesores)
            .Where(x =>
                x.Id != sesionIdExcluir
                && x.Fecha == fecha
                && x.Estado != EstadoSesionClase.Cancelada
                && x.Profesores.Any(p => profesorIds.Contains(p.ProfesorId))
            )
            .ToListAsync(ct);

        var horaFin = horaInicio.AddMinutes(duracionMinutos);

        foreach (var otra in sesiones)
        {
            if (!HorariosSeSuperponen(horaInicio, horaFin, otra.HoraInicio, otra.HoraFin))
            {
                continue;
            }

            throw new InvalidOperationException(
                "Uno de los profesores ya está asignado a otra clase en ese horario."
            );
        }
    }
}
