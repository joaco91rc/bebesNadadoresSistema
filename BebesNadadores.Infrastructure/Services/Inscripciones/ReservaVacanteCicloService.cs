using BebesNadadores.Infrastructure.Services.Recuperos;
using System.Data;
using BebesNadadores.Application.Inscripciones;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using BebesNadadores.Infrastructure.Services.Pagos;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Inscripciones;

public sealed class ReservaVacanteCicloService(
    IDbContextFactory<AppDbContext> factory,
    RegistradorCobros cobrador,
    GeneradorRecuperosClasesNoDictadas generadorCierres) : IReservaVacanteCicloService
{
    private static Task<bool> TieneInscripcionAnteriorAsync(AppDbContext db, Guid bebeId,
        DateOnly inicioCiclo, CancellationToken ct) => db.Inscripciones.AsNoTracking().AnyAsync(i =>
            i.BebeId == bebeId && i.FechaInicio < inicioCiclo && i.Estado != EstadoInscripcion.Cancelada, ct);

    private static string ObservacionCobro(int anio, bool ingresoNuevo) => ingresoNuevo
        ? $"Reserva vacante ciclo {anio} — pago adelantado primera cuota (nuevo ingreso)"
        : $"Reserva vacante ciclo {anio} — anticipo para primera cuota";

    private static string DetalleCobro(int anio, string turno, bool ingresoNuevo) => ingresoNuevo
        ? $"Pago adelantado primera cuota · Ciclo {anio} · {turno}"
        : $"Reserva de vacante · Ciclo {anio} · {turno}";

    /// <summary>
    /// Consulta de sólo lectura para el panel de vacantes del ciclo seleccionado.
    /// Se cuenta por BebeId, nunca se suman una reserva y su inscripción como dos lugares.
    /// El cálculo se hace para el día de inicio del ciclo, igual que la validación al reservar.
    /// </summary>
    public async Task<IReadOnlyList<DisponibilidadTurnoCicloDto>> ObtenerDisponibilidadAsync(
        Guid cicloLectivoId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var ciclo = await db.CiclosLectivos.AsNoTracking()
            .Where(x => x.Id == cicloLectivoId)
            .Select(x => new { x.Id, x.FechaInicio })
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("El ciclo lectivo seleccionado no existe.");

        var turnos = await db.Turnos.AsNoTracking()
            .Where(x => x.CicloLectivoId == ciclo.Id
                && x.Estado == EstadoTurno.Activo
                && x.VigenteDesde <= ciclo.FechaInicio
                && (!x.VigenteHasta.HasValue || x.VigenteHasta.Value >= ciclo.FechaInicio))
            .Select(x => new
            {
                x.Id, x.NivelId, Nivel = x.Nivel.Nombre, NivelOrden = x.Nivel.Orden,
                x.Nombre, x.DiaSemana, x.HoraInicio, x.Cupo
            })
            .OrderBy(x => x.NivelOrden).ThenBy(x => x.DiaSemana).ThenBy(x => x.HoraInicio)
            .ToListAsync(ct);
        if (turnos.Count == 0) return [];
        var idsTurnos = turnos.Select(x => x.Id).ToList();

        var inscripciones = await db.InscripcionesTurnos.AsNoTracking()
            .Where(x => idsTurnos.Contains(x.TurnoId)
                && x.Inscripcion.Estado == EstadoInscripcion.Activa
                && x.Inscripcion.FechaInicio <= ciclo.FechaInicio
                && (!x.Inscripcion.FechaFin.HasValue
                    || x.Inscripcion.FechaFin.Value >= ciclo.FechaInicio))
            .Select(x => new { x.TurnoId, x.Inscripcion.BebeId })
            .Distinct().ToListAsync(ct);

        var reservas = await db.ReservasVacantesCiclo.AsNoTracking()
            .Where(x => x.CicloLectivoId == ciclo.Id
                && idsTurnos.Contains(x.TurnoId)
                && x.Estado != EstadoReservaVacanteCiclo.Cancelada)
            .Select(x => new { x.TurnoId, x.BebeId, x.InscripcionId })
            .ToListAsync(ct);

        var inscripcionesPorTurno = inscripciones.ToLookup(x => x.TurnoId);
        var reservasPorTurno = reservas.ToLookup(x => x.TurnoId);
        var salida = new List<DisponibilidadTurnoCicloDto>(turnos.Count);
        foreach (var turno in turnos)
        {
            var idsInscritos = inscripcionesPorTurno[turno.Id]
                .Select(x => x.BebeId).ToHashSet();
            var reservasTurno = reservasPorTurno[turno.Id].ToList();
            var idsAsociados = reservasTurno.Where(x => x.InscripcionId.HasValue)
                .Select(x => x.BebeId).ToHashSet();
            var idsPendientes = reservasTurno.Where(x => !x.InscripcionId.HasValue)
                .Select(x => x.BebeId).ToHashSet();
            var idsOcupantes = idsInscritos.ToHashSet();
            idsOcupantes.UnionWith(idsAsociados);
            idsOcupantes.UnionWith(idsPendientes);

            // Clasificación disjunta: asociados > pendientes > inscripciones directas.
            // Así la barra y los subtotales coinciden con el total de personas reales.
            var asociados = idsOcupantes.Count(idsAsociados.Contains);
            var pendientes = idsOcupantes.Count(id => !idsAsociados.Contains(id) && idsPendientes.Contains(id));
            var directos = idsOcupantes.Count - asociados - pendientes;
            var libres = Math.Max(0, turno.Cupo - idsOcupantes.Count);
            salida.Add(new DisponibilidadTurnoCicloDto(
                turno.Id, turno.NivelId, turno.Nivel, turno.NivelOrden,
                turno.Nombre, turno.DiaSemana, turno.HoraInicio,
                turno.Cupo, directos, asociados, pendientes,
                idsOcupantes.Count, libres));
        }
        return salida;
    }

    public async Task<decimal?> ObtenerTarifaIngresoAsync(Guid cicloLectivoId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var ciclo = await db.CiclosLectivos.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cicloLectivoId, ct)
            ?? throw new InvalidOperationException("El ciclo lectivo no existe.");
        return await TarifaIngresoAsync(db, ciclo.FechaInicio, ct);
    }

    // Mismo plan que la formalización y mismo período que el generador mensual.
    private static async Task<decimal?> TarifaIngresoAsync(AppDbContext db, DateOnly inicio, CancellationToken ct)
    {
        var planes = await db.Planes.AsNoTracking().Where(x => x.Activo && x.VecesPorSemana == 1)
            .Select(x => x.Id).ToListAsync(ct);
        if (planes.Count != 1) return null;
        var planId = planes[0];
        var periodo = new DateOnly(inicio.Year, inicio.Month, 1);
        return await db.TarifasPlan.AsNoTracking()
            .Where(x => x.PlanId == planId && x.VigenciaDesde <= periodo
                && (!x.VigenciaHasta.HasValue || x.VigenciaHasta.Value >= periodo))
            .OrderByDescending(x => x.VigenciaDesde)
            .Select(x => (decimal?)x.PrecioMensual).FirstOrDefaultAsync(ct);
    }

    public async Task<Guid> RegistrarAsync(RegistrarReservaVacanteDto datos, CancellationToken ct = default)
    {
        if (datos.UsuarioId == Guid.Empty) throw new InvalidOperationException("No se identificó el usuario que registra la reserva.");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        var ciclo = await db.CiclosLectivos.FirstOrDefaultAsync(x => x.Id == datos.CicloLectivoId, ct)
            ?? throw new InvalidOperationException("El ciclo lectivo no existe.");
        if (ciclo.Anio <= hoy.Year || ciclo.FechaInicio <= hoy || ciclo.Estado == EstadoCicloLectivo.Cerrado)
            throw new InvalidOperationException("Las reservas sólo pueden registrarse para un ciclo FUTURO.");
        var turno = await db.Turnos.FirstOrDefaultAsync(x => x.Id == datos.TurnoId, ct)
            ?? throw new InvalidOperationException("El horario del ciclo no existe.");
        if (turno.CicloLectivoId != ciclo.Id || turno.Estado != EstadoTurno.Activo
            || turno.VigenteDesde > ciclo.FechaInicio
            || (turno.VigenteHasta.HasValue && turno.VigenteHasta.Value < ciclo.FechaInicio))
            throw new InvalidOperationException("Seleccioná un turno vigente al inicio de ese ciclo futuro.");
        if ((datos.BebeId == Guid.Empty) == (datos.NuevoBebe is null))
            throw new InvalidOperationException("Seleccioná un alumno existente o completá el alta de uno nuevo, no ambos.");
        var bebe = datos.NuevoBebe is { } nuevo
            ? await CrearBebeReservaAsync(db, nuevo, datos.UsuarioId, hoy, ciclo.FechaInicio, ct)
            : await db.Bebes.Include(x => x.Responsables).FirstOrDefaultAsync(x => x.Id == datos.BebeId, ct)
                ?? throw new InvalidOperationException("El alumno no existe.");
        if (bebe.Estado != EstadoBebe.Activo)
            throw new InvalidOperationException("El alumno está inactivo.");
        // La restricción única sigue vigente. Una reserva impaga cancelada se puede
        // reactivar SIN insertar una segunda fila (y sin perder trazabilidad de auditoría).
        var anterior = await db.ReservasVacantesCiclo
            .FirstOrDefaultAsync(x => x.BebeId == bebe.Id && x.CicloLectivoId == ciclo.Id, ct);
        if (anterior is not null &&
            (anterior.Estado != EstadoReservaVacanteCiclo.Cancelada ||
             anterior.PagoId.HasValue || anterior.InscripcionId.HasValue))
            throw new InvalidOperationException("Ya existe una reserva para este alumno y ciclo.");


        var ingresoNuevo = datos.NuevoBebe is not null ||
            !await TieneInscripcionAnteriorAsync(db, bebe.Id, ciclo.FechaInicio, ct);
        var importe = ImportesReservaVacante.Validar(datos.ImporteNuevoIngreso ?? ImportesReservaVacante.Renovacion);
        if (ingresoNuevo)
        {
            var tarifa = await TarifaIngresoAsync(db, ciclo.FechaInicio, ct)
                ?? throw new InvalidOperationException("Configurá la tarifa vigente al inicio del ciclo para el único plan activo de una vez por semana.");
            var cuota = ImportesReservaVacante.CalcularIngreso(tarifa, datos.TipoDescuento, datos.ValorDescuento);
            importe = ImportesReservaVacante.Validar(datos.ImporteNuevoIngreso ?? cuota);
        }
        else if (datos.TipoDescuento.HasValue || datos.ValorDescuento.HasValue)
            throw new InvalidOperationException("El descuento de este formulario corresponde a ingresos nuevos.");

        Guid? pagoId = null;
        if (datos.CobrarAhora)
        {
            // Sólo aquí se registra dinero real y se afecta Caja/Banco.
            var responsableId = bebe.Responsables.OrderByDescending(x => x.EsContactoPrincipal)
                .Select(x => (Guid?)x.ResponsableId).FirstOrDefault();
            var detalle = DetalleCobro(ciclo.Anio, turno.Nombre, ingresoNuevo);
            var cobro = await cobrador.RegistrarAsync(db,
                new NuevoCobro(bebe, responsableId, importe, datos.MedioPago,
                    datos.CuentaBancariaId, null,
                    ObservacionCobro(ciclo.Anio, ingresoNuevo),
                    Array.Empty<Cuota>(), detalle, datos.UsuarioId, EsReservaVacante: !ingresoNuevo), ct);
            pagoId = cobro.Pago.Id;
        }

        var reserva = anterior ?? new ReservaVacanteCiclo
        {
            Id = Guid.NewGuid(), BebeId = bebe.Id, CicloLectivoId = ciclo.Id,
            CreadoPorUsuarioId = datos.UsuarioId
        };
        reserva.TurnoId = turno.Id;
        reserva.PagoId = pagoId;
        reserva.Importe = importe;
        reserva.TipoDescuento = datos.TipoDescuento;
        reserva.ValorDescuento = datos.ValorDescuento;
        reserva.Estado = EstadoReservaVacanteCiclo.Confirmada;
        reserva.FechaReservaUtc = DateTimeOffset.UtcNow;
        if (anterior is null)
            db.ReservasVacantesCiclo.Add(reserva);
        else
        {
            reserva.ModificadoUtc = DateTimeOffset.UtcNow;
            reserva.ModificadoPorUsuarioId = datos.UsuarioId;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return reserva.Id;
    }

    private static async Task<Bebe> CrearBebeReservaAsync(
        AppDbContext db, NuevoBebeReservaDto datos, Guid usuarioId, DateOnly hoy,
        DateOnly inicioCiclo, CancellationToken ct)
    {
        static string Requerido(string? valor, int max, string campo)
        {
            var texto = valor?.Trim() ?? "";
            if (texto.Length == 0 || texto.Length > max)
                throw new InvalidOperationException($"Completá {campo} (máximo {max} caracteres).");
            return texto;
        }
        static string? Dni(string? valor)
        {
            if (string.IsNullOrWhiteSpace(valor)) return null;
            var texto = valor.Trim().Replace(".", "").Replace(" ", "").Replace("-", "");
            if (texto.Length > 20 || texto.Length == 0 || !texto.All(char.IsAsciiDigit))
                throw new InvalidOperationException("Ingresá un DNI válido, sólo números.");
            return texto;
        }
        var nombre = Requerido(datos.Nombre, 100, "el nombre del bebé");
        var apellido = Requerido(datos.Apellido, 100, "el apellido del bebé");
        var dni = Dni(datos.Dni);
        if (datos.FechaNacimiento == default || datos.FechaNacimiento > hoy)
            throw new InvalidOperationException("Ingresá la fecha de nacimiento real del bebé.");
        var bebe = new Bebe
        {
            Id = Guid.NewGuid(), Nombre = nombre, Apellido = apellido,
            FechaNacimiento = datos.FechaNacimiento, Sexo = datos.Sexo, Dni = dni,
            FechaAlta = hoy, Estado = EstadoBebe.Activo, CreadoPorUsuarioId = usuarioId
        };
        if (bebe.AlcanzoEdadMaxima(inicioCiclo))
            throw new InvalidOperationException("El bebé tendrá 7 años o más al comienzo del ciclo.");
        if (!Enum.IsDefined(datos.Sexo) || !Enum.IsDefined(datos.Relacion))
            throw new InvalidOperationException("Revisá el sexo y vínculo seleccionados.");
        if (await db.Bebes.AnyAsync(x => (dni != null && x.Dni == dni)
            || (x.Nombre.ToLower() == nombre.ToLower() && x.Apellido.ToLower() == apellido.ToLower()
                && x.FechaNacimiento == datos.FechaNacimiento), ct))
            throw new InvalidOperationException("Ya existe una ficha coincidente. Seleccioná el bebé existente o revisá sus datos.");

        var nombreResp = Requerido(datos.NombreResponsable, 100, "el nombre del responsable");
        var apellidoResp = Requerido(datos.ApellidoResponsable, 100, "el apellido del responsable");
        var telefono = Requerido(datos.Telefono, 50, "el teléfono del responsable");
        var dniResp = Dni(datos.DniResponsable);
        var email = datos.Email?.Trim() ?? "";
        if (email.Length > 200 || (email.Length > 0 && !System.Net.Mail.MailAddress.TryCreate(email, out _)))
            throw new InvalidOperationException("Revisá el correo electrónico del responsable.");
        var responsable = dniResp is null ? null : await db.Responsables.SingleOrDefaultAsync(x => x.Dni == dniResp, ct);
        if (responsable is not null && (!responsable.Activo
            || !string.Equals(responsable.Nombre.Trim(), nombreResp, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(responsable.Apellido.Trim(), apellidoResp, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("El DNI del responsable ya existe con otros datos. Revisá la ficha antes de continuar.");
        if (responsable is null)
        {
            responsable = new Responsable
            {
                Id = Guid.NewGuid(), Nombre = nombreResp, Apellido = apellidoResp, Dni = dniResp,
                Telefono = telefono, WhatsApp = BebesNadadores.Infrastructure.Services.Comunicaciones.WhatsAppService.NormalizarParaGuardar(telefono), Email = email, Activo = true,
                CreadoPorUsuarioId = usuarioId
            };
            db.Responsables.Add(responsable);
        }
        bebe.Responsables.Add(new BebeResponsable
        {
            BebeId = bebe.Id, ResponsableId = responsable.Id, Responsable = responsable,
            Relacion = datos.Relacion, EsContactoPrincipal = true
        });
        db.Bebes.Add(bebe);
        // Persistir dentro de la misma transacción: el cobrador puede consultar al responsable.
        await db.SaveChangesAsync(ct);
        return bebe;
    }

    /// <summary>
    /// Cobro posterior: mantiene el mismo Id de reserva y el mismo turno.
    /// Usa el registrador habitual dentro de una única transacción serializable.
    /// </summary>
    public async Task<Guid> CobrarPendienteAsync(
        Guid reservaId, MedioPago medioPago, Guid? cuentaBancariaId, Guid usuarioId,
        CancellationToken ct = default, decimal? importeNuevoIngreso = null)
    {
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("No se identificó al usuario que registra el cobro.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var reserva = await db.ReservasVacantesCiclo
            .Include(x => x.CicloLectivo)
            .Include(x => x.Turno)
            .Include(x => x.Bebe).ThenInclude(x => x.Responsables)
            .FirstOrDefaultAsync(x => x.Id == reservaId, ct)
            ?? throw new InvalidOperationException("La reserva indicada no existe.");

        if (reserva.Estado == EstadoReservaVacanteCiclo.Cancelada)
            throw new InvalidOperationException("No se puede cobrar una reserva cancelada.");
        if (reserva.PagoId.HasValue)
            throw new InvalidOperationException("La reserva ya está pagada. No se registró otro cobro.");
        if (reserva.Bebe.Estado != EstadoBebe.Activo)
            throw new InvalidOperationException("El alumno está inactivo.");
        var cicloComenzado = BebesNadadores.Domain.Common.FechaArgentina.Hoy >= reserva.CicloLectivo.FechaInicio;
        if (reserva.CicloLectivo.Estado == EstadoCicloLectivo.Cerrado ||
            (cicloComenzado && !reserva.InscripcionId.HasValue))
            throw new InvalidOperationException("El ciclo está cerrado o ya comenzó sin inscripción asociada. Revisá el cobro manualmente.");
        if (reserva.Turno.CicloLectivoId != reserva.CicloLectivoId ||
            reserva.Turno.Estado != EstadoTurno.Activo ||
            reserva.Turno.VigenteDesde > reserva.CicloLectivo.FechaInicio ||
            (reserva.Turno.VigenteHasta.HasValue &&
             reserva.Turno.VigenteHasta.Value < reserva.CicloLectivo.FechaInicio))
            throw new InvalidOperationException("El turno de la reserva ya no está vigente.");

        var responsableId = reserva.Bebe.Responsables
            .OrderByDescending(x => x.EsContactoPrincipal)
            .Select(x => (Guid?)x.ResponsableId).FirstOrDefault();
        var ingresoNuevo = !await TieneInscripcionAnteriorAsync(db, reserva.BebeId, reserva.CicloLectivo.FechaInicio, ct);
        var importe = ImportesReservaVacante.Validar(importeNuevoIngreso ?? reserva.Importe);
        // Si fue formalizada y el ciclo comenzó, imputar únicamente a su primera cuota.
        // Si todavía no se generó, el mecanismo habitual aplicará el anticipo al generarla.
        var cuotas = new List<Cuota>();
        if (cicloComenzado && reserva.InscripcionId is Guid inscripcionId)
        {
            var primerPeriodo = new DateOnly(reserva.CicloLectivo.FechaInicio.Year, reserva.CicloLectivo.FechaInicio.Month, 1);
            var primera = await db.Cuotas.Include(x => x.Imputaciones).SingleOrDefaultAsync(x =>
                x.InscripcionId == inscripcionId && x.Periodo == primerPeriodo, ct);
            if (primera is not null)
            {
                if (primera.Estado == EstadoCuota.Anulada || primera.Importe - primera.Imputaciones.Sum(x => x.Importe) < importe)
                    throw new InvalidOperationException("El importe supera el saldo de la primera cuota o está anulada. Revisá la cuenta corriente.");
                cuotas.Add(primera);
            }
        }
        var detalle = DetalleCobro(reserva.CicloLectivo.Anio, reserva.Turno.Nombre, ingresoNuevo);
        var cobro = await cobrador.RegistrarAsync(db,
            new NuevoCobro(reserva.Bebe, responsableId, importe,
                medioPago, cuentaBancariaId, null,
                ObservacionCobro(reserva.CicloLectivo.Anio, ingresoNuevo),
                cuotas, detalle, usuarioId, EsReservaVacante: !ingresoNuevo), ct);

        reserva.Estado = cuotas.Count > 0 ? EstadoReservaVacanteCiclo.Aplicada : EstadoReservaVacanteCiclo.Confirmada;
        reserva.Importe = importe;
        reserva.PagoId = cobro.Pago.Id;
        reserva.ModificadoUtc = DateTimeOffset.UtcNow;
        reserva.ModificadoPorUsuarioId = usuarioId;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return cobro.Pago.Id;
    }

    /// <summary>
    /// Únicamente reservas impagas y no formalizadas. Liberar el cupo no toca Caja,
    /// los pagos, ni las inscripciones de ciclos anteriores.
    /// </summary>
    public async Task CancelarPendienteAsync(
        Guid reservaId, Guid usuarioId, CancellationToken ct = default)
    {
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("No se identificó al usuario.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var reserva = await db.ReservasVacantesCiclo.Include(x => x.CicloLectivo)
            .FirstOrDefaultAsync(x => x.Id == reservaId, ct)
            ?? throw new InvalidOperationException("La reserva no existe.");
        if (reserva.Estado == EstadoReservaVacanteCiclo.Cancelada)
            throw new InvalidOperationException("La reserva ya está cancelada.");
        if (reserva.PagoId.HasValue || reserva.InscripcionId.HasValue)
            throw new InvalidOperationException("Sólo se puede liberar una reserva sin pago ni inscripción asociada.");
        if (BebesNadadores.Domain.Common.FechaArgentina.Hoy >= reserva.CicloLectivo.FechaInicio)
            throw new InvalidOperationException("El ciclo ya comenzó. No se puede liberar desde este formulario.");

        reserva.Estado = EstadoReservaVacanteCiclo.Cancelada;
        reserva.ModificadoUtc = DateTimeOffset.UtcNow;
        reserva.ModificadoPorUsuarioId = usuarioId;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ReservaVacanteItemDto>> ListarAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var reservas = await db.ReservasVacantesCiclo.AsNoTracking().Include(x => x.Bebe)
            .Include(x => x.CicloLectivo).Include(x => x.Turno).Include(x => x.Pago)
            .OrderByDescending(x => x.CicloLectivo.Anio).ThenBy(x => x.Bebe.Apellido)
            .ToListAsync(ct);
        var ids = reservas.Select(x => x.BebeId).Distinct().ToList();
        var primeras = await db.Inscripciones.AsNoTracking()
            .Where(i => ids.Contains(i.BebeId) && i.Estado != EstadoInscripcion.Cancelada)
            .GroupBy(i => i.BebeId).Select(g => new { BebeId = g.Key, Inicio = g.Min(i => i.FechaInicio) })
            .ToDictionaryAsync(x => x.BebeId, x => x.Inicio, ct);
        return reservas.Select(x => new ReservaVacanteItemDto(x.Id, x.BebeId,
            $"{x.Bebe.Nombre} {x.Bebe.Apellido}".Trim(), x.CicloLectivo.Anio,
            x.TurnoId, x.Turno.Nombre, x.Importe, x.Estado, x.FechaReservaUtc, x.PagoId,
            x.InscripcionId, x.FechaFormalizacionUtc, x.Pago?.FechaUtc,
            !primeras.TryGetValue(x.BebeId, out var inicio) || inicio >= x.CicloLectivo.FechaInicio,
            x.TipoDescuento, x.ValorDescuento)).ToList();
    }


    /// <summary>
    /// Vista previa de solamente lecturas. La validación se repite dentro de
    /// la transacción del COMMIT para evitar asociar reservas obsoletas.
    /// </summary>
    public async Task<IReadOnlyList<ReservaFormalizacionItemDto>> PrevisualizarFormalizacionAsync(
        Guid cicloLectivoId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var datos = await PrepararAsync(db, cicloLectivoId, ct);
        return datos.Evaluaciones.Select(x => new ReservaFormalizacionItemDto(
            x.Reserva.Id, Nombre(x.Reserva.Bebe),
            x.Reserva.Turno.Nombre, x.Reserva.Importe,
            x.Reserva.InscripcionId.HasValue, x.Error is null && !x.Reserva.InscripcionId.HasValue,
            x.Reserva.InscripcionId.HasValue ? "Inscripción ya asociada" : x.Error ?? "Lista para asociar"
        )).ToList();
    }

    public async Task<FormalizacionCicloResultadoDto> FormalizarInscripcionesAsync(
        Guid cicloLectivoId, Guid usuarioId, CancellationToken ct = default)
    {
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("No se identificó al usuario que formaliza inscripciones.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var datos = await PrepararAsync(db, cicloLectivoId, ct);
        var errores = new List<string>();
        var asociadas = 0;
        var nuevosBebes = new HashSet<Guid>();
        var previas = 0;
        var plan = datos.Plan;
        var hoyUtc = DateTimeOffset.UtcNow;

        foreach (var item in datos.Evaluaciones)
        {
            var reserva = item.Reserva;
            if (reserva.InscripcionId.HasValue)
            {
                previas++;
                continue;
            }
            if (item.Error is not null)
            {
                errores.Add($"{Nombre(reserva.Bebe)}: {item.Error}");
                continue;
            }
            if (plan is null)
            {
                errores.Add($"{Nombre(reserva.Bebe)}: no existe un plan activo de una vez por semana.");
                continue;
            }

            var inicio = datos.Ciclo.FechaInicio;
            var inicioAnterior = inicio.AddDays(-1);
            var anteriores = datos.Inscripciones
                .Where(x => x.BebeId == reserva.BebeId
                    && x.Estado == EstadoInscripcion.Activa
                    && x.FechaInicio < inicio
                    && (!x.FechaFin.HasValue || x.FechaFin.Value >= inicio))
                .ToList();

            // Cerrar el período viejo sin alterar cuotas ni asistencias ya registradas.
            foreach (var anterior in anteriores)
            {
                anterior.FechaFin = inicioAnterior;
                anterior.ModificadoUtc = hoyUtc;
                anterior.ModificadoPorUsuarioId = usuarioId;
            }

            var inscripcion = new Inscripcion
            {
                Id = Guid.NewGuid(),
                BebeId = reserva.BebeId,
                PlanId = plan.Id,
                FechaInicio = inicio,
                FechaFin = datos.Ciclo.FechaFin,
                Estado = EstadoInscripcion.Activa,
                MedioPagoPreferido = anteriores.OrderByDescending(x => x.FechaInicio)
                    .FirstOrDefault()?.MedioPagoPreferido ?? reserva.Pago!.MedioPago,
                TipoDescuento = reserva.TipoDescuento,
                ValorDescuento = reserva.ValorDescuento,
                MotivoDescuento = reserva.TipoDescuento.HasValue ? "Descuento por hermano" : null,
                Observaciones = $"Ciclo {datos.Ciclo.Anio}. Asociada desde reserva de vacante {reserva.Id}.",
                CreadoPorUsuarioId = usuarioId
            };
            inscripcion.Turnos.Add(new InscripcionTurno
            {
                InscripcionId = inscripcion.Id,
                TurnoId = reserva.TurnoId,
                EsPrincipal = true
            });
            db.Inscripciones.Add(inscripcion);
            reserva.InscripcionId = inscripcion.Id;
            reserva.FechaFormalizacionUtc = hoyUtc;
            reserva.ModificadoUtc = hoyUtc;
            reserva.ModificadoPorUsuarioId = usuarioId;
            nuevosBebes.Add(reserva.BebeId);
            asociadas++;
        }

        if (asociadas > 0)
        {
            await db.SaveChangesAsync(ct);
            await generadorCierres.GenerarProgramadosParaBebesAsync(db, nuevosBebes, ct);
        }
        await tx.CommitAsync(ct);
        return new FormalizacionCicloResultadoDto(asociadas, previas, errores.Count, errores);
    }

    /// <summary>
    /// Antes del inicio del ciclo un cambio de horario no afecta clases históricas:
    /// se mueve la reserva y, si ya existe, su inscripción futura.
    /// </summary>
    public async Task CambiarTurnoAsync(Guid reservaId, Guid turnoDestinoId, Guid usuarioId,
        CancellationToken ct = default)
    {
        if (usuarioId == Guid.Empty) throw new InvalidOperationException("No se identificó el usuario.");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var reserva = await db.ReservasVacantesCiclo
            .Include(x => x.CicloLectivo)
            .Include(x => x.Inscripcion).ThenInclude(x => x!.Turnos)
            .FirstOrDefaultAsync(x => x.Id == reservaId, ct)
            ?? throw new InvalidOperationException("La reserva no existe.");

        if (reserva.Estado == EstadoReservaVacanteCiclo.Cancelada)
            throw new InvalidOperationException("No se puede mover una reserva cancelada.");
        if (BebesNadadores.Domain.Common.FechaArgentina.Hoy >= reserva.CicloLectivo.FechaInicio)
            throw new InvalidOperationException(
                "Este ciclo ya comenzó. El cambio de turno requiere registrar una fecha de aplicación para conservar la asistencia histórica.");
        if (reserva.TurnoId == turnoDestinoId) return;

        var destino = await db.Turnos.FirstOrDefaultAsync(x => x.Id == turnoDestinoId, ct)
            ?? throw new InvalidOperationException("El turno elegido no existe.");
        if (destino.CicloLectivoId != reserva.CicloLectivoId || destino.Estado != EstadoTurno.Activo
            || destino.VigenteDesde > reserva.CicloLectivo.FechaInicio
            || (destino.VigenteHasta.HasValue && destino.VigenteHasta.Value < reserva.CicloLectivo.FechaInicio))
            throw new InvalidOperationException("El turno no está vigente al inicio del mismo ciclo lectivo.");


        if (reserva.InscripcionId.HasValue)
        {
            var inscripcion = reserva.Inscripcion
                ?? throw new InvalidOperationException("La inscripción vinculada a la reserva no existe.");
            var relaciones = inscripcion.Turnos.ToList();
            if (relaciones.Count != 1 || relaciones[0].TurnoId != reserva.TurnoId)
                throw new InvalidOperationException("La inscripción tiene otra configuración de turnos; revisala manualmente.");
            db.InscripcionesTurnos.Remove(relaciones[0]);
            db.InscripcionesTurnos.Add(new InscripcionTurno
            {
                InscripcionId = inscripcion.Id,
                TurnoId = destino.Id,
                EsPrincipal = true
            });
        }
        reserva.TurnoId = destino.Id;
        reserva.ModificadoUtc = DateTimeOffset.UtcNow;
        reserva.ModificadoPorUsuarioId = usuarioId;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private sealed record Evaluacion(ReservaVacanteCiclo Reserva, string? Error);

    private sealed record DatosFormalizacion(
        CicloLectivo Ciclo, Plan? Plan,
        List<Inscripcion> Inscripciones, List<Evaluacion> Evaluaciones);

    private static string Nombre(Bebe bebe) => $"{bebe.Nombre} {bebe.Apellido}".Trim();


    private static async Task<DatosFormalizacion> PrepararAsync(
        AppDbContext db, Guid cicloId, CancellationToken ct)
    {
        var ciclo = await db.CiclosLectivos.FirstOrDefaultAsync(x => x.Id == cicloId, ct)
            ?? throw new InvalidOperationException("El ciclo lectivo seleccionado no existe.");
        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        if (ciclo.Estado == EstadoCicloLectivo.Cerrado || ciclo.FechaFin < hoy)
            throw new InvalidOperationException("No se pueden asociar inscripciones a un ciclo cerrado o finalizado.");

        var reservas = await db.ReservasVacantesCiclo
            .Include(x => x.Bebe).Include(x => x.Turno).Include(x => x.Pago)
            .Where(x => x.CicloLectivoId == cicloId)
            .OrderBy(x => x.Bebe.Apellido).ThenBy(x => x.Bebe.Nombre)
            .ToListAsync(ct);

        var planes = await db.Planes.AsNoTracking()
            .Where(x => x.Activo && x.VecesPorSemana == 1).ToListAsync(ct);
        var plan = planes.Count == 1 ? planes[0] : null;
        var idsBebe = reservas.Select(x => x.BebeId).Distinct().ToList();
        var inscripciones = await db.Inscripciones
            .Include(x => x.Turnos).ThenInclude(x => x.Turno)
            .Where(x => idsBebe.Contains(x.BebeId) && x.Estado == EstadoInscripcion.Activa
                && x.FechaInicio <= ciclo.FechaFin
                && (!x.FechaFin.HasValue || x.FechaFin.Value >= ciclo.FechaInicio))
            .ToListAsync(ct);
        // No truncar inscripciones anteriores con cuotas ya generadas para el nuevo período.
        var inscripcionesAnterioresIds = inscripciones
            .Where(x => x.FechaInicio < ciclo.FechaInicio).Select(x => x.Id).ToList();
        var primerPeriodo = new DateOnly(ciclo.FechaInicio.Year, ciclo.FechaInicio.Month, 1);
        var cuotasPrevias = await db.Cuotas.AsNoTracking()
            .Where(x => inscripcionesAnterioresIds.Contains(x.InscripcionId)
                && x.Periodo >= primerPeriodo && x.Estado != EstadoCuota.Anulada)
            .Select(x => x.InscripcionId).Distinct().ToListAsync(ct);
        var cuotasPreviasIds = cuotasPrevias.ToHashSet();
        var turnoIds = reservas.Select(x => x.TurnoId).Distinct().ToList();
        var regularesTurno = await db.InscripcionesTurnos.AsNoTracking()
            .Where(x => turnoIds.Contains(x.TurnoId)
                && x.Inscripcion.Estado == EstadoInscripcion.Activa
                && x.Inscripcion.FechaInicio <= ciclo.FechaInicio
                && (!x.Inscripcion.FechaFin.HasValue || x.Inscripcion.FechaFin.Value >= ciclo.FechaInicio))
            .Select(x => new { x.TurnoId, x.Inscripcion.BebeId })
            .ToListAsync(ct);
        var todasReservas = await db.ReservasVacantesCiclo.AsNoTracking()
            .Where(x => turnoIds.Contains(x.TurnoId) && x.Estado != EstadoReservaVacanteCiclo.Cancelada)
            .Select(x => new { x.TurnoId, x.BebeId })
            .ToListAsync(ct);

        var evaluaciones = new List<Evaluacion>();
        foreach (var reserva in reservas)
        {
            string? error = null;
            if (reserva.InscripcionId.HasValue)
            {
                evaluaciones.Add(new Evaluacion(reserva, null));
                continue;
            }
            if (ciclo.FechaInicio.Day != 1)
                error = "El ciclo comienza a mitad de mes: revisar la primera cuota antes de asociar";
            else if (ciclo.Estado != EstadoCicloLectivo.Publicado)
                error = "Primero publicá la grilla del ciclo lectivo";
            else if (reserva.Estado == EstadoReservaVacanteCiclo.Cancelada)
                error = "Reserva cancelada";
            else if (reserva.Bebe.Estado != EstadoBebe.Activo)
                error = "Alumno inactivo";
            else if (!reserva.PagoId.HasValue || reserva.Pago is null)
                error = "Reserva pendiente de pago: cobrar antes de asociar la inscripción";
            else if (reserva.Pago.AnuladoUtc.HasValue)
                error = "El pago de reserva está anulado";
            else if (reserva.Turno.CicloLectivoId != cicloId
                || reserva.Turno.Estado != EstadoTurno.Activo
                || reserva.Turno.VigenteDesde > ciclo.FechaInicio
                || (reserva.Turno.VigenteHasta.HasValue && reserva.Turno.VigenteHasta.Value < ciclo.FechaInicio))
                error = "El turno reservado no está vigente al inicio del ciclo";
            else if (planes.Count != 1)
                error = "Debe existir exactamente un plan ACTIVO de una vez por semana";
            else if (inscripciones.Any(x => x.BebeId == reserva.BebeId
                && x.FechaInicio < ciclo.FechaInicio && cuotasPreviasIds.Contains(x.Id)))
                error = "Ya hay cuotas futuras en la inscripción anterior; revisar antes de asociar";
            else if (inscripciones.Any(x => x.BebeId == reserva.BebeId
                && (x.FechaInicio >= ciclo.FechaInicio
                    || x.Turnos.Any(t => t.Turno.CicloLectivoId == cicloId))))
                error = "Ya existe una inscripción para este ciclo; no se creó otra";

            evaluaciones.Add(new Evaluacion(reserva, error));
        }
        return new DatosFormalizacion(ciclo, plan, inscripciones, evaluaciones);
    }
}
