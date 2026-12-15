using BebesNadadores.Application.Configuracion;
using System.Data;
using BebesNadadores.Application.Recuperos;
using BebesNadadores.Application.Recuperos.Dtos;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using BebesNadadores.Infrastructure.Services.Turnera;
using Microsoft.EntityFrameworkCore;
using BebesNadadores.Application.Turnera;

namespace BebesNadadores.Infrastructure.Services.Recuperos;

public sealed class RecuperosService(
    IDbContextFactory<AppDbContext> factory,
    ITurneraService turneraService,
    IConfiguracionSistemaService configuracionService)
    : IRecuperosService
    {
    // La fecha de generación sigue siendo la de la clase original.
    // Restaurar una ausencia es distinto de adelantar un crédito por cierre o feriado.
    private static bool EsAusenciaRegularAvisada(Recuperacion recuperacion) =>
        recuperacion.Tipo == TipoRecuperacion.AusenciaConAviso
        && recuperacion.SesionOrigenId.HasValue
        && recuperacion.AsistenciaOrigen is { Estado: EstadoAsistencia.AusenteConAviso, EsRecupero: false } ausencia
        && ausencia.SesionClaseId == recuperacion.SesionOrigenId.Value
        && ausencia.BebeId == recuperacion.BebeId;

    private static bool EsDiaNoLaborableProgramadoRecuperable(Recuperacion recuperacion) =>
        recuperacion.Tipo == TipoRecuperacion.ClaseNoDictada
        && recuperacion.SesionOrigen is { Estado: EstadoSesionClase.Cancelada } origen
        && origen.DiaNoLaborable is
        {
            Tipo: TipoDiaNoLaborable.CierreNatatorio or TipoDiaNoLaborable.Feriado,
            Activo: true,
            GeneraRecupero: true
        } cierre
        && cierre.Fecha == origen.Fecha;

    private static bool PuedeAdelantarse(Recuperacion recuperacion) =>
        EsAusenciaRegularAvisada(recuperacion) || EsDiaNoLaborableProgramadoRecuperable(recuperacion);

    private static bool PermiteFechaUso(Recuperacion recuperacion, DateOnly fecha) =>
        fecha >= recuperacion.FechaGeneracion || PuedeAdelantarse(recuperacion);

    private sealed record NivelVigente(Guid BebeId, string Nivel, DateOnly Desde, DateOnly? Hasta,
        DateOnly TurnoDesde, DateOnly? TurnoHasta);

    private static async Task<List<NivelVigente>> NivelesVigentesAsync(AppDbContext db, Guid[] bebes, CancellationToken ct) =>
        await db.InscripcionesTurnos.AsNoTracking()
            .Where(x => bebes.Contains(x.Inscripcion.BebeId) && x.Inscripcion.Estado == EstadoInscripcion.Activa
                && x.Turno.Estado == EstadoTurno.Activo)
            .Select(x => new NivelVigente(x.Inscripcion.BebeId, x.Turno.Nivel.Nombre, x.Inscripcion.FechaInicio,
                x.Inscripcion.FechaFin, x.Turno.VigenteDesde, x.Turno.VigenteHasta)).ToListAsync(ct);

    private static bool NivelCompatible(Recuperacion r, DateOnly fecha, string? origen, string destino,
        IReadOnlyList<NivelVigente> niveles)
    {
        if (fecha.Year > r.FechaGeneracion.Year)
        {
            var vigentes = niveles.Where(x => x.BebeId == r.BebeId && x.Desde <= fecha
                && (!x.Hasta.HasValue || x.Hasta.Value >= fecha) && x.TurnoDesde <= fecha
                && (!x.TurnoHasta.HasValue || x.TurnoHasta.Value >= fecha)).ToList();
            if (vigentes.Count > 0)
                return vigentes.Any(x => CompatibilidadNivelesRecupero.Permite(x.Nivel, destino));
        }
        return CompatibilidadNivelesRecupero.Permite(origen, destino);
    }

    private static TimeOnly HoraArgentina() =>
        TimeOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-3)).DateTime);

    // =========================================================
    // PANEL
    // =========================================================

    public async Task<RecuperosPanelDto>
    ObtenerPanelAsync(
        DateOnly desde,
        DateOnly hasta,
        CancellationToken ct = default)
{
    if (hasta < desde)
    {
        throw new InvalidOperationException(
            "La fecha Hasta no puede ser anterior a Desde.");
    }


    // =====================================================
    // ASEGURAR SESIONES DEL PERÍODO
    // =====================================================

    await turneraService
        .ObtenerAgendaAsync(
            desde,
            hasta,
            ct);


    await using var db =
        await factory.CreateDbContextAsync(ct);


    var hoy =
        BebesNadadores.Domain.Common.FechaArgentina.Hoy;


    await ActualizarVencidosAsync(
        db,
        hoy,
        ct);

    
    // =====================================================
    // RECUPEROS ACTIVOS
    // =====================================================

    var recuperaciones =
        await db.Recuperaciones
            .AsNoTracking()

            .Include(x =>
                x.Bebe)

            .Include(x => x.NivelOrigen)
            .Include(x => x.AsistenciaOrigen)

            .Include(x =>
                x.SesionOrigen)
                .ThenInclude(x =>
                    x.Nivel)

            .Include(x =>
                x.SesionOrigen)
                .ThenInclude(x =>
                    x.Turno)
            .Include(x => x.SesionOrigen)
                .ThenInclude(x => x!.DiaNoLaborable)

            .Include(x =>
                x.SesionUso)

            .Where(x => x.Bebe.Estado == EstadoBebe.Activo &&
                (x.Estado == EstadoRecuperacion.Disponible || x.Estado == EstadoRecuperacion.Reservada))

            .OrderBy(x =>
                x.FechaVencimiento == null)

            .ThenBy(x =>
                x.FechaVencimiento)

            .ThenBy(x =>
                x.Bebe.Apellido)

            .ThenBy(x =>
                x.Bebe.Nombre)

            .ToListAsync(ct);


    var ciclosVigencia = await VigenciaRecuperos.ObtenerCiclosAsync(db, ct);
    var recuperosDto =
        recuperaciones
            .Select(x =>
                new RecuperacionActivaDto(
                    x.Id,

                    x.BebeId,

                    $"{x.Bebe.Nombre} {x.Bebe.Apellido}"
                        .Trim(),

                    (x.NivelOrigenId ?? x.SesionOrigen!.NivelId),

                    (x.NivelOrigen?.Nombre ?? x.SesionOrigen!.Nivel.Nombre),

                    x.Tipo,

                    x.Estado,

                    x.FechaGeneracion,

                    x.FechaVencimiento,

                    x.SinVencimiento,

                    (x.SesionOrigen?.Fecha ?? x.FechaGeneracion),

                    (x.SesionOrigen?.HoraInicio ?? TimeOnly.MinValue),

                    (x.SesionOrigen?.Turno.Nombre ?? x.Tipo.ObtenerTexto()),

                    x.SesionUsoId,

                    x.SesionUso?.Fecha,

                    x.SesionUso?.HoraInicio,
                    EsAusenciaRegularAvisada(x) && x.SesionOrigen is { Estado: EstadoSesionClase.Programada },
                    x.FechaVencimiento.HasValue ? VigenciaRecuperos.DiasRestantes(hoy, x.FechaVencimiento.Value, ciclosVigencia) : null,
                    PuedeAdelantarse(x),
                    x.Tipo == TipoRecuperacion.Manual ? x.ObservacionesRegularizacion : null))
            .ToList();


    // =====================================================
    // SESIONES DEL PERÍODO
    // =====================================================

    var sesiones =
        await db.SesionesClase
            .AsNoTracking()

            .Include(x =>
                x.Nivel)

            .Include(x =>
                x.Turno)
                .ThenInclude(x =>
                    x.Profesores)
                        .ThenInclude(x =>
                            x.Profesor)

            .Where(x =>
                x.Fecha >= desde
                &&
                x.Fecha <= hasta
                &&
                x.Estado ==
                    EstadoSesionClase.Programada)

            .OrderBy(x =>
                x.Fecha)

            .ThenBy(x =>
                x.HoraInicio)

            .ToListAsync(ct);


    // =====================================================
    // SI NO HAY SESIONES
    // =====================================================

    if (sesiones.Count == 0)
    {
        var resumenSinSesiones =
            new RecuperosResumenDto(

                recuperosDto.Count(x =>
                    x.Estado ==
                        EstadoRecuperacion.Disponible),

                recuperosDto.Count(x =>
                    x.Estado ==
                        EstadoRecuperacion.Disponible
                    &&
                    x.FechaVencimiento.HasValue
                    &&
                    x.FechaVencimiento.Value >= hoy
                    &&
                    x.FechaVencimiento.Value <=
                        hoy.AddDays(7)),

                recuperosDto.Count(x =>
                    x.Estado ==
                        EstadoRecuperacion.Reservada),

                0);


        return new RecuperosPanelDto(
            resumenSinSesiones,
            recuperosDto,
            []);
    }


    var turnoIds =
        sesiones
            .Select(x =>
                x.TurnoId)
            .Distinct()
            .ToList();


    var sesionIds =
        sesiones
            .Select(x =>
                x.Id)
            .ToList();


    // =====================================================
    // OCUPACIÓN DE CADA CLASE
    //
    // Misma cuenta que la Turnera y el alta de bebé
    // (CalculadoraCupoSesion): regulares + clase inicial +
    // recuperos, menos los que avisaron que faltan.
    // =====================================================

    var ocupaciones =
        await CalculadoraCupoSesion.CalcularAsync(
            db,
            sesiones,
            ct);


    // =====================================================
    // ARMAR LUGARES PARA RECUPERO
    // =====================================================

    var vacantes =
        new List<VacanteRecuperoDto>();


    foreach (var sesion in sesiones)
    {
        var ocupacion =
            ocupaciones[sesion.Id];

        var libresParaRecupero = Math.Max(0, sesion.Cupo - (ocupacion.Esperados - ocupacion.AusentesConAviso));


        // -------------------------------------------------
        // PROFESORES
        // -------------------------------------------------

        var profesores =
            sesion
                .Turno
                .Profesores

                .OrderByDescending(x =>
                    x.EsPrincipal)

                .ThenBy(x =>
                    x.Profesor.Apellido)

                .ThenBy(x =>
                    x.Profesor.Nombre)

                .Select(x =>
                    $"{x.Profesor.Nombre} " +
                    $"{x.Profesor.Apellido}")

                .Select(x =>
                    x.Trim())

                .ToList();


       vacantes.Add(
    new VacanteRecuperoDto(
        sesion.Id,
        sesion.TurnoId,
        sesion.Fecha,
        sesion.HoraInicio,
        sesion.HoraFin,
        sesion.NivelId,
        sesion.Nivel.Nombre,
        sesion.Turno.Nombre,
        sesion.Cupo,
        ocupacion.Regulares,
        ocupacion.AusentesConAviso,
        ocupacion.Recuperos,
        ocupacion.VacantesFijas,
        ocupacion.AusentesConAviso,
        libresParaRecupero,
        profesores,
        ocupacion.ClaseInicial,
        ocupacion.Esperados - ocupacion.AusentesConAviso));
    }


    // =====================================================
    // RESUMEN
    // =====================================================

    var disponibles =
        recuperosDto.Count(x =>
            x.Estado ==
                EstadoRecuperacion.Disponible);


    var reservadosTotal =
        recuperosDto.Count(x =>
            x.Estado ==
                EstadoRecuperacion.Reservada);


    var vencenProximos =
        recuperosDto.Count(x =>
            x.Estado ==
                EstadoRecuperacion.Disponible
            &&
            x.FechaVencimiento.HasValue
            &&
            x.FechaVencimiento.Value >= hoy
            &&
            x.FechaVencimiento.Value <=
                hoy.AddDays(7));


    /*
     * Ahora este número representa exclusivamente
     * lugares temporales todavía disponibles.
     */
    var lugaresSemana =
        vacantes.Sum(x =>
            x.VacantesParaRecupero);


    var resumen =
        new RecuperosResumenDto(
            disponibles,
            vencenProximos,
            reservadosTotal,
            lugaresSemana);


    return new RecuperosPanelDto(
        resumen,
        recuperosDto,
        vacantes);
}

// =========================================================
// CLASES COMPATIBLES PARA UN RECUPERO
// =========================================================

public async Task<IReadOnlyList<VacanteRecuperoDto>>
    ListarClasesCompatiblesAsync(
        Guid recuperacionId,
        DateOnly desde,
        DateOnly hasta,
        bool respetarDiaPreferido = true,
        CancellationToken ct = default)
{
    if (hasta < desde)
    {
        throw new InvalidOperationException(
            "La fecha Hasta no puede ser anterior a Desde.");
    }


    await using var db =
        await factory.CreateDbContextAsync(ct);


    var hoy =
        BebesNadadores.Domain.Common.FechaArgentina.Hoy;


    await ActualizarVencidosAsync(
        db,
        hoy,
        ct);


    // =====================================================
    // RECUPERO
    // =====================================================

    var recuperacion =
        await db.Recuperaciones
            .AsNoTracking()

            .Include(x =>
                x.Bebe)

            .Include(x =>
                x.SesionOrigen)
                .ThenInclude(x => x!.DiaNoLaborable)
            .Include(x => x.AsistenciaOrigen)

            .FirstOrDefaultAsync(
                x =>
                    x.Id ==
                        recuperacionId,
                ct)

        ?? throw new InvalidOperationException(
            "El recupero indicado no existe.");


    if (recuperacion.Bebe.Estado != EstadoBebe.Activo || recuperacion.Estado != EstadoRecuperacion.Disponible)
    {
        return [];
    }


    // =====================================================
    // PREFERENCIA EN LISTA DE ESPERA
    // =====================================================

    var solicitud =
        await db.ListaEspera
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x =>
                    x.RecuperacionId ==
                        recuperacionId

                    &&

                    (
                        x.Estado ==
                            EstadoListaEspera.Activa

                        ||

                        x.Estado ==
                            EstadoListaEspera.Notificada
                    ),
                ct);


    var diaPreferido =
        solicitud?.DiaPreferido;


    var franja =
        solicitud?.FranjaHoraria
        ?? FranjaHoraria.Indistinta;


    // =====================================================
    // RANGO REAL
    // =====================================================

    var fechaDesde =
        desde < hoy
            ? hoy
            : desde;


    // Ausencias avisadas y cierres programados recuperables pueden usarse
    // desde hoy aunque la clase original sea posterior. Otros tipos no.
    if (!PuedeAdelantarse(recuperacion) && fechaDesde <
        recuperacion.FechaGeneracion)
    {
        fechaDesde =
            recuperacion.FechaGeneracion;
    }


    var fechaHasta =
        hasta;


    if (recuperacion.FechaVencimiento.HasValue &&
        recuperacion.FechaVencimiento.Value <
        fechaHasta)
    {
        fechaHasta =
            recuperacion.FechaVencimiento.Value;
    }


    if (fechaHasta < fechaDesde)
    {
        return [];
    }


    // Los grupos mixtos 3 a 6 también admiten recuperos de 3-4 y 5-6.
    var nivelOrigenId = recuperacion.NivelOrigenId
        ?? recuperacion.SesionOrigen?.NivelId
        ?? recuperacion.Bebe.NivelActualId;
    if (!nivelOrigenId.HasValue) return [];
    var todosNiveles = await db.Niveles.AsNoTracking()
        .Select(n => new { n.Id, n.Nombre }).ToListAsync(ct);
    var origen = todosNiveles.FirstOrDefault(n => n.Id == nivelOrigenId.Value);
    if (origen is null) return [];
    var nivelesVigentes = fechaHasta.Year > recuperacion.FechaGeneracion.Year
        ? await NivelesVigentesAsync(db, [recuperacion.BebeId], ct) : new List<NivelVigente>();
    var destinosCompatibles = todosNiveles
        .Where(n => CompatibilidadNivelesRecupero.Permite(origen.Nombre, n.Nombre))
        .Select(n => n.Id).ToArray();

    // =====================================================
    // SESIONES
    // =====================================================

    var horaActual = HoraArgentina();
    var query =
        db.SesionesClase
            .AsNoTracking()

            .Include(x =>
                x.Nivel)

            .Include(x =>
                x.Turno)
                .ThenInclude(x =>
                    x.Profesores)
                    .ThenInclude(x =>
                        x.Profesor)

            .Where(x =>
                x.Estado ==
                    EstadoSesionClase.Programada

                &&

                x.Fecha >=
                    fechaDesde

                &&

                x.Fecha <=
                    fechaHasta

                &&

                (destinosCompatibles.Contains(x.NivelId) || x.Fecha.Year > recuperacion.FechaGeneracion.Year)

                && (x.Fecha > hoy || x.HoraInicio > horaActual)

                &&

                x.Id !=
                    recuperacion.SesionOrigenId);


    var sesiones =
        await query
            .OrderBy(x =>
                x.Fecha)
            .ThenBy(x =>
                x.HoraInicio)
            .ToListAsync(ct);


    if (sesiones.Count == 0)
    {
        return [];
    }


    // =====================================================
    // TURNOS DONDE EL BEBÉ YA ES REGULAR
    // =====================================================

    var turnoIds =
        sesiones
            .Select(x =>
                x.TurnoId)
            .Distinct()
            .ToList();


    var inscripcionesBebe =
        await db.InscripcionesTurnos
            .AsNoTracking()

            .Include(x =>
                x.Inscripcion)

            .Where(x =>
                turnoIds.Contains(
                    x.TurnoId)

                &&

                x.Inscripcion.BebeId ==
                    recuperacion.BebeId)

            .ToListAsync(ct);


    // =====================================================
    // ARMAR RESULTADO
    // =====================================================

    var idsSesiones = sesiones.Select(x => x.Id).ToArray();
    var ocupadasPorElAlumno = (await db.Recuperaciones.AsNoTracking()
        .Where(r => r.BebeId == recuperacion.BebeId && r.SesionUsoId.HasValue && idsSesiones.Contains(r.SesionUsoId.Value)
            && (r.Estado == EstadoRecuperacion.Reservada || r.Estado == EstadoRecuperacion.Utilizada))
        .Select(r => r.SesionUsoId!.Value).ToListAsync(ct)).ToHashSet();
    ocupadasPorElAlumno.UnionWith(await db.ReservasSesionesClase.AsNoTracking()
        .Where(r => r.BebeId == recuperacion.BebeId && idsSesiones.Contains(r.SesionClaseId) && r.Estado == EstadoReservaSesion.Activa)
        .Select(r => r.SesionClaseId).ToListAsync(ct));
    ocupadasPorElAlumno.UnionWith(await db.Asistencias.AsNoTracking()
        .Where(a => a.BebeId == recuperacion.BebeId && idsSesiones.Contains(a.SesionClaseId) && a.Estado != EstadoAsistencia.Pendiente)
        .Select(a => a.SesionClaseId).ToListAsync(ct));
    var resultado = new List<VacanteRecuperoDto>();


    foreach (var sesion in sesiones)
    {
        if (ocupadasPorElAlumno.Contains(sesion.Id)) continue;
        if (!NivelCompatible(recuperacion, sesion.Fecha, origen.Nombre, sesion.Nivel.Nombre, nivelesVigentes)) continue;
        /*
         * No puede recuperar en un turno al que
         * ya pertenece regularmente.
         */
        var yaEsRegular =
            inscripcionesBebe.Any(x =>
                x.TurnoId ==
                    sesion.TurnoId

                &&

                InscripcionValidaEnFecha(
                    x.Inscripcion,
                    sesion.Fecha));


        if (yaEsRegular)
        {
            continue;
        }


        // -------------------------------------------------
        // DÍA PREFERIDO
        // -------------------------------------------------

        if (respetarDiaPreferido &&
            diaPreferido.HasValue)
        {
            var diaSesion =
                ObtenerDiaSemana(
                    sesion.Fecha);


            if (diaSesion !=
                diaPreferido.Value)
            {
                continue;
            }
        }


        // -------------------------------------------------
        // FRANJA HORARIA
        // -------------------------------------------------
        //
        // Las preferencias son opcionales para la búsqueda manual.
        //

        if (respetarDiaPreferido && !CoincideFranjaListaEspera(
            franja,
            sesion.HoraInicio))
        {
            continue;
        }


        // -------------------------------------------------
        // DISPONIBILIDAD
        // -------------------------------------------------

        var ocupacion =
            await CalculadoraCupoSesion.CalcularAsync(
                db,
                sesion,
                ct);


        


        var profesores =
            sesion
                .Turno
                .Profesores

                .OrderByDescending(x =>
                    x.EsPrincipal)

                .ThenBy(x =>
                    x.Profesor.Apellido)

                .ThenBy(x =>
                    x.Profesor.Nombre)

                .Select(x =>
                    $"{x.Profesor.Nombre} {x.Profesor.Apellido}"
                        .Trim())

                .ToList();


        resultado.Add(
            new VacanteRecuperoDto(
                sesion.Id,
                sesion.TurnoId,
                sesion.Fecha,
                sesion.HoraInicio,
                sesion.HoraFin,
                sesion.NivelId,
                sesion.Nivel.Nombre,
                sesion.Turno.Nombre,
                sesion.Cupo,
                ocupacion.Regulares,
                ocupacion.AusentesConAviso,
                ocupacion.Recuperos,
                ocupacion.VacantesFijas,
                ocupacion.AusentesConAviso,
                Math.Max(0, sesion.Cupo - (ocupacion.Esperados - ocupacion.AusentesConAviso)),
                profesores,
                ocupacion.ClaseInicial,
                ocupacion.Esperados - ocupacion.AusentesConAviso));
    }


    return resultado;
}

    // =========================================================
    // CANDIDATOS PARA UNA SESIÓN
    // =========================================================

   public async Task<IReadOnlyList<CandidatoRecuperoDto>>
    ListarCandidatosAsync(
        Guid sesionClaseId,
        CancellationToken ct = default)
{
    await using var db =
        await factory.CreateDbContextAsync(ct);


    var hoy =
        BebesNadadores.Domain.Common.FechaArgentina.Hoy;


    await ActualizarVencidosAsync(
        db,
        hoy,
        ct);


    // =========================================================
    // SESIÓN
    // =========================================================

    var sesion =
        await db.SesionesClase
            .AsNoTracking()

            .Include(x =>
                x.Nivel)

            .FirstOrDefaultAsync(
                x =>
                    x.Id ==
                        sesionClaseId,
                ct)

        ?? throw new InvalidOperationException(
            "La clase seleccionada no existe.");


    if (sesion.Estado !=
        EstadoSesionClase.Programada)
    {
        throw new InvalidOperationException(
            "Sólo puede asignar recuperos a una clase programada.");
    }


    if (sesion.Fecha < hoy || (sesion.Fecha == hoy && sesion.HoraInicio <= HoraArgentina()))
    {
        throw new InvalidOperationException(
            "No puede asignar un recupero a una clase que ya comenzó.");
    }


    // =========================================================
    // ALUMNOS REGULARES DE ESE TURNO
    // =========================================================

    var relaciones =
        await db.InscripcionesTurnos
            .AsNoTracking()

            .Include(x =>
                x.Inscripcion)

            .Where(x =>
                x.TurnoId ==
                    sesion.TurnoId)

            .ToListAsync(ct);


    var bebesRegulares =
        relaciones
            .Where(x =>
                InscripcionValidaEnFecha(
                    x.Inscripcion,
                    sesion.Fecha))

            .Select(x =>
                x.Inscripcion.BebeId)

            .ToHashSet();


    // =========================================================
    // DÍA DE LA SESIÓN
    // =========================================================

    var diaSesion =
        ObtenerDiaSemana(
            sesion.Fecha);


    // Recuperos de grupos 3-4 y 5-6 también pueden usar clases 3 a 6.
    var niveles = await db.Niveles.AsNoTracking()
        .Select(n => new { n.Id, n.Nombre }).ToListAsync(ct);
    var origenesCompatibles = niveles
        .Where(n => CompatibilidadNivelesRecupero.Permite(n.Nombre, sesion.Nivel.Nombre))
        .Select(n => n.Id).ToArray();

    // =========================================================
    // LISTA DE ESPERA
    //
    // MUY IMPORTANTE:
    //
    // Tener recupero disponible NO significa querer usarlo.
    //
    // Sólo tomamos bebés que la administrativa haya agregado
    // explícitamente a Lista de espera.
    // =========================================================

    var solicitudes =
        await db.ListaEspera
            .AsNoTracking()

            .Include(x =>
                x.Bebe)

            .Include(x =>
                x.Recuperacion)
                    .ThenInclude(x =>
                        x!.SesionOrigen)
                    .ThenInclude(x => x!.DiaNoLaborable)
            .Include(x => x.Recuperacion)
                .ThenInclude(x => x!.AsistenciaOrigen)

            .Where(x =>
                (
                    x.Estado ==
                        EstadoListaEspera.Activa

                    ||

                    x.Estado ==
                        EstadoListaEspera.Notificada
                )

                &&
                (origenesCompatibles.Contains(x.NivelId) || (x.Recuperacion != null && x.Recuperacion.FechaGeneracion.Year < sesion.Fecha.Year))

                &&
                x.RecuperacionId.HasValue

                &&
                x.Recuperacion != null

                &&
                x.Recuperacion.Estado ==
                    EstadoRecuperacion.Disponible

                &&
                !x.Recuperacion.SesionUsoId.HasValue

                &&
                (
                    !x.Recuperacion.FechaVencimiento.HasValue
                    ||
                    x.Recuperacion.FechaVencimiento.Value >=
                        sesion.Fecha
                )

                &&
                (
                    !x.DiaPreferido.HasValue
                    ||
                    x.DiaPreferido.Value ==
                        diaSesion
                ))

            .ToListAsync(ct);


    // =========================================================
    // FILTRAR FRANJA Y OTRAS REGLAS
    // =========================================================

    var bebesYaReservados = (await db.Recuperaciones.AsNoTracking()
        .Where(r => r.SesionUsoId == sesion.Id && (r.Estado == EstadoRecuperacion.Reservada || r.Estado == EstadoRecuperacion.Utilizada))
        .Select(r => r.BebeId).ToListAsync(ct)).ToHashSet();
    bebesYaReservados.UnionWith(await db.ReservasSesionesClase.AsNoTracking()
        .Where(r => r.SesionClaseId == sesion.Id && r.Estado == EstadoReservaSesion.Activa)
        .Select(r => r.BebeId).ToListAsync(ct));
    bebesYaReservados.UnionWith(await db.Asistencias.AsNoTracking()
        .Where(a => a.SesionClaseId == sesion.Id && a.Estado != EstadoAsistencia.Pendiente)
        .Select(a => a.BebeId).ToListAsync(ct));
    var nivelesVigentes = await NivelesVigentesAsync(db, solicitudes.Select(x => x.BebeId).Distinct().ToArray(), ct);
    var ciclosVigencia = await VigenciaRecuperos.ObtenerCiclosAsync(db, ct);
    var candidatos =
        solicitudes.Where(x => x.Bebe.Estado == EstadoBebe.Activo && !bebesYaReservados.Contains(x.BebeId))
            .Where(x => PermiteFechaUso(x.Recuperacion!, sesion.Fecha))
            .Where(x => NivelCompatible(x.Recuperacion!, sesion.Fecha,
                niveles.FirstOrDefault(n => n.Id == (x.Recuperacion!.NivelOrigenId ?? x.Recuperacion.SesionOrigen?.NivelId ?? x.NivelId))?.Nombre,
                sesion.Nivel.Nombre, nivelesVigentes))

            /*
             * Si ya es alumno habitual de este mismo turno,
             * no tiene sentido utilizar el recupero acá.
             */
            .Where(x =>
                !bebesRegulares.Contains(
                    x.BebeId))

            /*
             * No usamos como recuperación la misma sesión
             * que originó el recupero.
             */
            .Where(x =>
                x.Recuperacion!.SesionOrigenId !=
                    sesion.Id)

            /*
             * Respetamos la franja solicitada por la familia.
             */
            .Where(x =>
                CoincideFranjaListaEspera(
                    x.FranjaHoraria,
                    sesion.HoraInicio))

            .Select(x =>
            {
                var recuperacion =
                    x.Recuperacion!;


                var diasRestantes =
                    recuperacion
                        .FechaVencimiento
                        .HasValue

                        ? VigenciaRecuperos.DiasRestantes(hoy, recuperacion.FechaVencimiento.Value, ciclosVigencia)

                        : (int?)null;


                var tienePreferencias =
                    x.DiaPreferido.HasValue
                    ||
                    x.FranjaHoraria !=
                        FranjaHoraria.Indistinta;


                return new CandidatoRecuperoDto(
                    recuperacion.Id,

                    x.BebeId,

                    $"{x.Bebe.Nombre} {x.Bebe.Apellido}"
                        .Trim(),

                    recuperacion.Tipo,

                    (recuperacion.SesionOrigen?.Fecha ?? recuperacion.FechaGeneracion),

                    recuperacion.FechaVencimiento,

                    diasRestantes,

                    tienePreferencias,

                    tienePreferencias,

                    ObtenerPreferenciaListaEsperaTexto(
                        x.DiaPreferido,
                        x.FranjaHoraria));
            })

            /*
             * Primero los que vencen antes.
             */
            .OrderBy(x =>
                x.FechaVencimiento
                ??
                DateOnly.MaxValue)

            /*
             * Luego los que tenían una preferencia concreta
             * y esta clase coincide con ella.
             */
            .ThenByDescending(x =>
                x.CoincidePreferencia)

            .ThenBy(x =>
                x.Bebe)

            .ToList();


    return candidatos;
}
private static bool CoincideFranjaListaEspera(
    FranjaHoraria franja,
    TimeOnly hora)
{
    return franja switch
    {
        FranjaHoraria.Indistinta =>
            true,

        FranjaHoraria.Manana =>
            hora <
                new TimeOnly(12, 0),

        FranjaHoraria.Tarde =>
            hora >=
                new TimeOnly(12, 0)
            &&
            hora <
                new TimeOnly(18, 0),

        FranjaHoraria.Noche =>
            hora >=
                new TimeOnly(18, 0),

        _ =>
            true
    };
}


private static string ObtenerPreferenciaListaEsperaTexto(
    DiaSemana? dia,
    FranjaHoraria franja)
{
    var diaTexto =
        dia.HasValue
            ? ObtenerDiaSemanaTexto(
                dia.Value)
            : "Cualquier día";


    var franjaTexto =
        ObtenerFranjaTexto(
            franja);


    return
        $"{diaTexto} · {franjaTexto}";
}

    // =========================================================
    // RESERVAR
    // =========================================================

    public Task ReservarAsync(
        Guid recuperacionId,
        Guid sesionClaseId,
        CancellationToken ct = default)
    {
        return ReintentoTransaccional.EjecutarAsync(
            () => ReservarInternoAsync(
                recuperacionId,
                sesionClaseId,
                ct),
            ct);
    }


    private async Task ReservarInternoAsync(
        Guid recuperacionId,
        Guid sesionClaseId,
        CancellationToken ct = default)
    {
        await using var db =
            await factory.CreateDbContextAsync(ct);


        await using var transaction =
            await db.Database
                .BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    ct);


        var hoy =
            BebesNadadores.Domain.Common.FechaArgentina.Hoy;


        await VigenciaRecuperos.ActualizarAsync(db, ct);

        var recuperacion =
            await db.Recuperaciones

                .Include(x =>
                    x.Bebe)
                .Include(x => x.SesionOrigen)
                    .ThenInclude(x => x!.DiaNoLaborable)
                .Include(x => x.AsistenciaOrigen)

                .FirstOrDefaultAsync(
                    x =>
                        x.Id ==
                            recuperacionId,
                    ct)
            ?? throw new InvalidOperationException(
                "El recupero indicado no existe.");


        if (recuperacion.Bebe.Estado != EstadoBebe.Activo)
            throw new InvalidOperationException("El alumno está dado de baja.");
        if (recuperacion.Estado !=
            EstadoRecuperacion.Disponible)
        {
            throw new InvalidOperationException(
                "El recupero ya no se encuentra disponible.");
        }


        if (
            recuperacion.FechaVencimiento.HasValue
            &&
            recuperacion.FechaVencimiento.Value <
                hoy)
        {
            recuperacion.Estado =
                EstadoRecuperacion.Vencida;


            await db.SaveChangesAsync(ct);

            await transaction.CommitAsync(ct);


            throw new InvalidOperationException(
                "El recupero se encuentra vencido.");
        }


        var sesion =
            await db.SesionesClase

                .Include(x =>
                    x.Nivel)

                .FirstOrDefaultAsync(
                    x =>
                        x.Id ==
                            sesionClaseId,
                    ct)
            ?? throw new InvalidOperationException(
                "La clase seleccionada no existe.");


        if (sesion.Estado !=
            EstadoSesionClase.Programada)
        {
            throw new InvalidOperationException(
                "La clase seleccionada no se encuentra programada.");
        }


        if (sesion.Fecha < hoy || (sesion.Fecha == hoy && sesion.HoraInicio <= HoraArgentina()))
        {
            throw new InvalidOperationException(
                "No puede reservar un recupero en una clase que ya comenzó.");
        }


        if (
            recuperacion.FechaVencimiento.HasValue
            &&
            sesion.Fecha >
                recuperacion.FechaVencimiento.Value)
        {
            throw new InvalidOperationException(
                "La clase seleccionada ocurre después del vencimiento del recupero.");
        }


        if (!PermiteFechaUso(recuperacion, sesion.Fecha))
        {
            throw new InvalidOperationException(
                "No puede utilizar un recupero antes de la clase que lo originó.");
        }


        // =====================================================
        // NIVEL
        // =====================================================

        var nivelOrigen = recuperacion.NivelOrigenId
            ?? recuperacion.SesionOrigen?.NivelId
            ?? recuperacion.Bebe.NivelActualId;
        var nombreOrigen = nivelOrigen.HasValue
            ? await db.Niveles.AsNoTracking()
                .Where(x => x.Id == nivelOrigen.Value)
                .Select(x => x.Nombre).FirstOrDefaultAsync(ct)
            : null;
        var nivelesVigentes = sesion.Fecha.Year > recuperacion.FechaGeneracion.Year
            ? await NivelesVigentesAsync(db, [recuperacion.BebeId], ct) : new List<NivelVigente>();
        if (!NivelCompatible(recuperacion, sesion.Fecha, nombreOrigen, sesion.Nivel.Nombre, nivelesVigentes))
        {
            throw new InvalidOperationException(
                "El nivel de la clase no es compatible con el recupero del alumno.");
        }


        // =====================================================
        // NO PUEDE SER ALUMNO REGULAR DEL MISMO TURNO
        // =====================================================

        var relacionesRegulares =
            await db.InscripcionesTurnos
                .AsNoTracking()

                .Include(x =>
                    x.Inscripcion)

                .Where(x =>
                    x.TurnoId ==
                        sesion.TurnoId
                    &&
                    x.Inscripcion.BebeId ==
                        recuperacion.BebeId)

                .ToListAsync(ct);


        if (
            relacionesRegulares.Any(x =>
                InscripcionValidaEnFecha(
                    x.Inscripcion,
                    sesion.Fecha)))
        {
            throw new InvalidOperationException(
                "El bebé ya asiste regularmente a ese turno.");
        }


        // =====================================================
        // VALIDAR CUPO OPERATIVO
        // =====================================================
        if (recuperacion.SesionOrigenId == sesion.Id
            || await db.Recuperaciones.AnyAsync(r => r.BebeId == recuperacion.BebeId && r.SesionUsoId == sesion.Id
                && (r.Estado == EstadoRecuperacion.Reservada || r.Estado == EstadoRecuperacion.Utilizada), ct)
            || await db.ReservasSesionesClase.AnyAsync(r => r.BebeId == recuperacion.BebeId && r.SesionClaseId == sesion.Id
                && r.Estado == EstadoReservaSesion.Activa, ct)
            || await db.Asistencias.AnyAsync(a => a.BebeId == recuperacion.BebeId && a.SesionClaseId == sesion.Id
                && a.Estado != EstadoAsistencia.Pendiente, ct))
            throw new InvalidOperationException("El alumno ya tiene una clase o recupero asociado a este horario.");

        // =====================================================
        // RESERVAR
        // =====================================================

        recuperacion.Estado =
            EstadoRecuperacion.Reservada;

        recuperacion.SesionUsoId =
            sesion.Id;

        recuperacion.UtilizadaUtc =
            null;

            // =========================================================
// MARCAR SOLICITUD DE LISTA DE ESPERA COMO ASIGNADA
// =========================================================

var solicitudesEspera =
    await db.ListaEspera
        .Where(x =>
            x.RecuperacionId ==
                recuperacion.Id

            &&
            (
                x.Estado ==
                    EstadoListaEspera.Activa

                ||

                x.Estado ==
                    EstadoListaEspera.Notificada
            ))

        .ToListAsync(ct);


foreach (var solicitud in solicitudesEspera)
{
    solicitud.Estado =
        EstadoListaEspera.Asignada;
}


        await db.SaveChangesAsync(ct);

        await transaction.CommitAsync(ct);
    }


    // Restaurar no es reservar un recupero: devuelve el lugar habitual y
    // cancela el beneficio y su eventual reserva en una sola transacción.
    public async Task<Guid> AcreditarManualAsync(Guid operacionId, Guid bebeId, string motivo,
        bool sinVencimiento, Guid usuarioId, CancellationToken ct = default)
    {
        if (operacionId == Guid.Empty || usuarioId == Guid.Empty || bebeId == Guid.Empty)
            throw new InvalidOperationException("No se identificó la operación, el alumno o el usuario.");
        motivo = motivo?.Trim() ?? string.Empty;
        if (motivo.Length < 5 || motivo.Length > 500)
            throw new InvalidOperationException("Ingresá un motivo de 5 a 500 caracteres.");
        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        var configuracion = await configuracionService.ObtenerAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var previo = await db.Recuperaciones.AsNoTracking().FirstOrDefaultAsync(r => r.Id == operacionId, ct);
        if (previo != null)
        {
            if (previo.BebeId != bebeId || previo.Tipo != TipoRecuperacion.Manual || previo.CreadoPorUsuarioId != usuarioId)
                throw new InvalidOperationException("La operación ya pertenece a otro registro.");
            return previo.Id;
        }
        var opciones = await db.InscripcionesTurnos.AsNoTracking()
            .Where(it => it.Inscripcion.BebeId == bebeId
                && it.Inscripcion.Bebe.Estado == EstadoBebe.Activo
                && it.Inscripcion.Estado == EstadoInscripcion.Activa
                && it.Inscripcion.FechaInicio <= hoy
                && (!it.Inscripcion.FechaFin.HasValue || it.Inscripcion.FechaFin.Value >= hoy)
                && it.Turno.Estado == EstadoTurno.Activo && it.Turno.VigenteDesde <= hoy
                && (!it.Turno.VigenteHasta.HasValue || it.Turno.VigenteHasta.Value >= hoy))
            .Select(it => new { it.InscripcionId, it.Turno.NivelId }).Distinct().ToListAsync(ct);
        if (opciones.Count != 1)
            throw new InvalidOperationException("El alumno debe tener una inscripción vigente con un único nivel asignado.");
        var opcion = opciones[0];
        DateOnly? fechaBase = sinVencimiento ? null : hoy.AddDays(configuracion.DiasVigenciaRecupero);
        var ciclos = await VigenciaRecuperos.ObtenerCiclosAsync(db, ct);
        db.Recuperaciones.Add(new Recuperacion
        {
            Id = operacionId, BebeId = bebeId, InscripcionId = opcion.InscripcionId,
            NivelOrigenId = opcion.NivelId, Tipo = TipoRecuperacion.Manual,
            Estado = EstadoRecuperacion.Disponible, FechaGeneracion = hoy,
            FechaVencimientoBase = fechaBase,
            FechaVencimiento = fechaBase.HasValue ? VigenciaRecuperos.Calcular(hoy, fechaBase.Value, ciclos) : null,
            ObservacionesRegularizacion = motivo, CreadoPorUsuarioId = usuarioId,
            CreadoUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return operacionId;
    }

    public Task RestaurarClaseOriginalAsync(Guid recuperacionId, Guid usuarioId, CancellationToken ct = default)
        => ReintentoTransaccional.EjecutarAsync(
            () => RestaurarClaseOriginalInternoAsync(recuperacionId, usuarioId, ct), ct);

    private async Task RestaurarClaseOriginalInternoAsync(Guid recuperacionId, Guid usuarioId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var recupero = await db.Recuperaciones.Include(x => x.Bebe)
            .Include(x => x.AsistenciaOrigen).Include(x => x.SesionOrigen).Include(x => x.SesionUso)
            .FirstOrDefaultAsync(x => x.Id == recuperacionId, ct)
            ?? throw new InvalidOperationException("El recupero no existe.");
        if (recupero.Bebe.Estado != EstadoBebe.Activo || !EsAusenciaRegularAvisada(recupero)
            || recupero.Estado is not (EstadoRecuperacion.Disponible or EstadoRecuperacion.Reservada)
            || recupero.UtilizadaUtc.HasValue)
            throw new InvalidOperationException("No se puede restaurar esta clase: el recupero no está disponible o ya fue utilizado.");

        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        var hora = HoraArgentina();
        bool EsFutura(SesionClase s) => s.Fecha > hoy || (s.Fecha == hoy && s.HoraInicio > hora);
        var origen = recupero.SesionOrigen;
        if (origen is null || origen.Estado != EstadoSesionClase.Programada || !EsFutura(origen))
            throw new InvalidOperationException("La clase original ya comenzó o no está programada.");

        var asistencia = recupero.AsistenciaOrigen!;
        // El bebé debe seguir perteneciendo a la clase original.
        var relaciones = await db.InscripcionesTurnos.AsNoTracking().Include(x => x.Inscripcion)
            .Where(x => x.TurnoId == origen.TurnoId && x.Inscripcion.BebeId == recupero.BebeId)
            .ToListAsync(ct);
        var vigentes = relaciones.Where(x => InscripcionValidaEnFecha(x.Inscripcion, origen.Fecha)).ToList();
        var primeras = await PrimeraClaseExcepcional.ObtenerFechasAsync(db,
            vigentes.Select(x => x.InscripcionId), origen.Fecha, ct);
        if (!vigentes.Any(x => !PrimeraClaseExcepcional.TodaviaNoComenzo(primeras, x.InscripcionId, origen.Fecha)))
            throw new InvalidOperationException("El bebé ya no pertenece a su turno original. Revisá su inscripción.");

        if (await db.Recuperaciones.AnyAsync(x => x.Id != recupero.Id && x.BebeId == recupero.BebeId
            && (x.SesionOrigenId == origen.Id || x.AsistenciaOrigenId == asistencia.Id)
            && x.Tipo == TipoRecuperacion.AusenciaConAviso && x.Estado != EstadoRecuperacion.Anulada, ct))
            throw new InvalidOperationException("Hay otro recupero asociado a la ausencia original. Revisá el historial.");
        if (await db.Recuperaciones.AnyAsync(x => x.Id != recupero.Id && x.BebeId == recupero.BebeId
            && x.SesionUsoId == origen.Id && (x.Estado == EstadoRecuperacion.Reservada || x.Estado == EstadoRecuperacion.Utilizada), ct))
            throw new InvalidOperationException("El bebé ya tiene otro recupero asociado a la clase original.");

        if (recupero.SesionUsoId is Guid destinoId)
        {
            if (recupero.SesionUso is null || !EsFutura(recupero.SesionUso)
                || await db.Asistencias.AnyAsync(x => x.SesionClaseId == destinoId && x.BebeId == recupero.BebeId
                    && x.EsRecupero && x.Estado != EstadoAsistencia.Pendiente, ct))
                throw new InvalidOperationException("La clase alternativa ya comenzó o tiene asistencia registrada. No se puede restaurar automáticamente.");
        }
        else if (recupero.Estado == EstadoRecuperacion.Reservada)
            throw new InvalidOperationException("El recupero reservado no tiene clase de destino. Revisá el historial.");

        var ocupacion = await CalculadoraCupoSesion.CalcularAsync(db, origen, ct);
        if (ocupacion.Libres < 1)
            throw new InvalidOperationException("La clase original no tiene cupo disponible. Liberá un lugar antes de restaurarla.");

        var ahora = DateTimeOffset.UtcNow;
        var solicitudes = await db.ListaEspera.Where(x => x.RecuperacionId == recupero.Id
            && (x.Estado == EstadoListaEspera.Activa || x.Estado == EstadoListaEspera.Notificada
                || x.Estado == EstadoListaEspera.Asignada)).ToListAsync(ct);
        foreach (var solicitud in solicitudes)
            solicitud.Estado = EstadoListaEspera.Cancelada;

        // Mantener el registro y su vínculo histórico, sin ausencia activa.
        asistencia.Estado = EstadoAsistencia.Pendiente;
        asistencia.RegistradaUtc = null;
        asistencia.RegistradaPorUsuarioId = null;
        asistencia.Observaciones = null;
        asistencia.ModificadoUtc = ahora;
        asistencia.ModificadoPorUsuarioId = usuarioId;
        recupero.Estado = EstadoRecuperacion.Anulada;
        recupero.SesionUsoId = null;
        recupero.UtilizadaUtc = null;
        recupero.ModificadoUtc = ahora;
        recupero.ModificadoPorUsuarioId = usuarioId;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // =========================================================
    // LIBERAR RESERVA
    // =========================================================

    public async Task LiberarReservaAsync(
        Guid recuperacionId,
        CancellationToken ct = default)
    {
        await using var db =
            await factory.CreateDbContextAsync(ct);


        await VigenciaRecuperos.ActualizarAsync(db, ct);

        var recuperacion =
            await db.Recuperaciones
                .FirstOrDefaultAsync(
                    x =>
                        x.Id ==
                            recuperacionId,
                    ct)
            ?? throw new InvalidOperationException(
                "El recupero indicado no existe.");


        if (recuperacion.Estado !=
            EstadoRecuperacion.Reservada)
        {
            throw new InvalidOperationException(
                "El recupero no posee una reserva activa.");
        }


        var hoy =
            BebesNadadores.Domain.Common.FechaArgentina.Hoy;


        if (
            recuperacion.FechaVencimiento.HasValue
            &&
            recuperacion.FechaVencimiento.Value <
                hoy)
        {
            recuperacion.Estado =
                EstadoRecuperacion.Vencida;


            await db.SaveChangesAsync(ct);


            throw new InvalidOperationException(
                "La reserva fue liberada, pero el recupero ya se encuentra vencido.");
        }


        recuperacion.Estado =
            EstadoRecuperacion.Disponible;

        recuperacion.SesionUsoId =
            null;

        recuperacion.UtilizadaUtc =
            null;

            var solicitudes =
    await db.ListaEspera
        .Where(x =>
            x.RecuperacionId ==
                recuperacion.Id

            &&
            x.Estado ==
                EstadoListaEspera.Asignada)

        .ToListAsync(ct);


foreach (var solicitud in solicitudes)
{
    solicitud.Estado =
        EstadoListaEspera.Activa;
}


        await db.SaveChangesAsync(ct);
    }


    // =========================================================
    // VENCIMIENTOS
    // =========================================================

    private static async Task ActualizarVencidosAsync(
        AppDbContext db,
        DateOnly hoy,
        CancellationToken ct)
    {
        await VigenciaRecuperos.ActualizarAsync(db, ct);

        var vencidos =
            await db.Recuperaciones

                .Where(x =>
                    (
                        x.Estado ==
                            EstadoRecuperacion.Disponible
                        ||
                        x.Estado ==
                            EstadoRecuperacion.Reservada
                    )
                    &&
                    x.FechaVencimiento.HasValue
                    &&
                    x.FechaVencimiento.Value <
                        hoy)

                .ToListAsync(ct);


        if (vencidos.Count == 0)
        {
            return;
        }


        foreach (var recuperacion in vencidos)
        {
            recuperacion.Estado =
                EstadoRecuperacion.Vencida;
        }


        await db.SaveChangesAsync(ct);
    }


    // =========================================================
    // PREFERENCIAS
    // =========================================================

    private static bool CoincidePreferencia(
        PreferenciaRecuperacion preferencia,
        DiaSemana dia,
        TimeOnly hora)
    {
        if (!preferencia.Activa)
        {
            return false;
        }


        if (preferencia.DiaSemana !=
            dia)
        {
            return false;
        }


        if (
            preferencia.HoraDesde.HasValue
            &&
            hora <
                preferencia.HoraDesde.Value)
        {
            return false;
        }


        if (
            preferencia.HoraHasta.HasValue
            &&
            hora >
                preferencia.HoraHasta.Value)
        {
            return false;
        }


        return preferencia.FranjaHoraria switch
        {
            FranjaHoraria.Indistinta =>
                true,

            FranjaHoraria.Manana =>
                hora <
                    new TimeOnly(12, 0),

            FranjaHoraria.Tarde =>
                hora >=
                    new TimeOnly(12, 0)
                &&
                hora <
                    new TimeOnly(18, 0),

            FranjaHoraria.Noche =>
                hora >=
                    new TimeOnly(18, 0),

            _ =>
                true
        };
    }


    private static string? ObtenerPreferenciaTexto(
        IReadOnlyCollection<PreferenciaRecuperacion> preferencias,
        DiaSemana dia,
        TimeOnly hora)
    {
        if (preferencias.Count == 0)
        {
            return null;
        }


        var coincidencia =
            preferencias
                .FirstOrDefault(x =>
                    CoincidePreferencia(
                        x,
                        dia,
                        hora));


        if (coincidencia is null)
        {
            return "Tiene preferencias configuradas en otros horarios";
        }


        var texto =
            $"{ObtenerDiaSemanaTexto(coincidencia.DiaSemana)} · " +
            $"{ObtenerFranjaTexto(coincidencia.FranjaHoraria)}";


        if (
            coincidencia.HoraDesde.HasValue
            ||
            coincidencia.HoraHasta.HasValue)
        {
            texto +=
                " · " +
                $"{coincidencia.HoraDesde?.ToString("HH:mm") ?? "--:--"}" +
                " a " +
                $"{coincidencia.HoraHasta?.ToString("HH:mm") ?? "--:--"}";
        }


        return texto;
    }


    // =========================================================
    // INSCRIPCIÓN VÁLIDA EN FECHA
    // =========================================================

    private static bool InscripcionValidaEnFecha(
        Inscripcion inscripcion,
        DateOnly fecha)
    {
        if (inscripcion.Estado is
            EstadoInscripcion.Cancelada
            or
            EstadoInscripcion.Pausada)
        {
            return false;
        }


        if (inscripcion.FechaInicio >
            fecha)
        {
            return false;
        }


        if (
            inscripcion.FechaFin.HasValue
            &&
            inscripcion.FechaFin.Value <
                fecha)
        {
            return false;
        }


        return true;
    }


    // =========================================================
    // DÍA DE LA SEMANA
    // =========================================================

    private static DiaSemana ObtenerDiaSemana(
        DateOnly fecha)
    {
        return fecha.DayOfWeek switch
        {
            DayOfWeek.Monday =>
                DiaSemana.Lunes,

            DayOfWeek.Tuesday =>
                DiaSemana.Martes,

            DayOfWeek.Wednesday =>
                DiaSemana.Miercoles,

            DayOfWeek.Thursday =>
                DiaSemana.Jueves,

            DayOfWeek.Friday =>
                DiaSemana.Viernes,

            DayOfWeek.Saturday =>
                DiaSemana.Sabado,

            DayOfWeek.Sunday =>
                DiaSemana.Domingo,

            _ =>
                throw new ArgumentOutOfRangeException()
        };
    }


    private static string ObtenerDiaSemanaTexto(
        DiaSemana dia)
    {
        return dia switch
        {
            DiaSemana.Lunes =>
                "Lunes",

            DiaSemana.Martes =>
                "Martes",

            DiaSemana.Miercoles =>
                "Miércoles",

            DiaSemana.Jueves =>
                "Jueves",

            DiaSemana.Viernes =>
                "Viernes",

            DiaSemana.Sabado =>
                "Sábado",

            DiaSemana.Domingo =>
                "Domingo",

            _ =>
                dia.ToString()
        };
    }


    private static string ObtenerFranjaTexto(
        FranjaHoraria franja)
    {
        return franja switch
        {
            FranjaHoraria.Indistinta =>
                "Horario indistinto",

            FranjaHoraria.Manana =>
                "Mañana",

            FranjaHoraria.Tarde =>
                "Tarde",

            FranjaHoraria.Noche =>
                "Noche",

            _ =>
                franja.ToString()
        };
    }
}