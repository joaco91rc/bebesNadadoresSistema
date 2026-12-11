using BebesNadadores.Application.Configuracion;
using BebesNadadores.Application.Cuotas;
using BebesNadadores.Application.Cuotas.Dtos;
using BebesNadadores.Application.Pagos;
using BebesNadadores.Domain.Entities;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BebesNadadores.Infrastructure.Services.Cuotas;

public sealed class GeneradorCuotasService(
    IDbContextFactory<AppDbContext> factory,
    IPagoService pagoService,
    IConfiguracionSistemaService configuracionService
) : IGeneradorCuotasService
{
    public async Task<RecalculoCuotaDto> PrevisualizarRecalculoAsync(Guid bebeId, Guid cuotaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var trx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var (_, vista) = await CalcularRecalculoAsync(db, bebeId, cuotaId, ct);
        await trx.CommitAsync(ct);
        return vista;
    }

    public Task AplicarRecalculoAsync(RecalculoCuotaDto esperado, Guid usuarioId, CancellationToken ct = default)
        => ReintentoTransaccional.EjecutarAsync(async () =>
        {
            if (usuarioId == Guid.Empty) throw new InvalidOperationException("Usuario inválido.");
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var trx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var (cuota, actual) = await CalcularRecalculoAsync(db, esperado.BebeId, esperado.CuotaId, ct);
            if (actual != esperado) throw new InvalidOperationException("La cuota, tarifa, descuentos o pagos cambiaron. Cerrá y volvé a calcular.");
            if (!actual.PermiteAplicar) throw new InvalidOperationException("El importe no cambió o es inferior a lo ya cobrado. Revisá los pagos antes de continuar.");
            cuota.Importe = actual.ImporteNuevo;
            cuota.Estado = actual.Pagado >= actual.ImporteNuevo ? EstadoCuota.Pagada
                : actual.Pagado > 0 ? EstadoCuota.Parcial
                : cuota.FechaVencimiento < BebesNadadores.Domain.Common.FechaArgentina.Hoy ? EstadoCuota.Vencida : EstadoCuota.Pendiente;
            cuota.ModificadoUtc = DateTimeOffset.UtcNow;
            cuota.ModificadoPorUsuarioId = usuarioId;
            await db.SaveChangesAsync(ct);
            await trx.CommitAsync(ct);
        }, ct);

    private static async Task<(Cuota Cuota, RecalculoCuotaDto Vista)> CalcularRecalculoAsync(
        AppDbContext db, Guid bebeId, Guid cuotaId, CancellationToken ct)
    {
        var cuota = await db.Cuotas.Include(x => x.Inscripcion).SingleOrDefaultAsync(
            x => x.Id == cuotaId && x.Inscripcion.BebeId == bebeId, ct)
            ?? throw new InvalidOperationException("No se encontró la cuota del bebé.");
        if (cuota.Estado == EstadoCuota.Anulada) throw new InvalidOperationException("No se puede recalcular una cuota anulada.");
        var descuentoPuntual = await db.Set<BonificacionCuota>().Where(x => x.CuotaId == cuotaId && x.AnuladaUtc == null)
            .SumAsync(x => (decimal?)x.Importe, ct) ?? 0m;
        var original = cuota.Inscripcion;
        var periodo = cuota.Periodo;
        var finMes = periodo.AddMonths(1).AddDays(-1);
        // Los cambios de descuento en el mismo mes pueden haber creado otra inscripción.
        // Solo se toma una posterior del mismo plan que corresponda a este período.
        var beneficio = await db.Inscripciones.AsNoTracking().Where(x => x.BebeId == bebeId
            && x.PlanId == original.PlanId && x.FechaInicio >= original.FechaInicio
            && x.FechaInicio <= finMes && (x.FechaFin == null || x.FechaFin >= periodo)
            && (x.Estado == EstadoInscripcion.Activa || x.Estado == EstadoInscripcion.Finalizada))
            .OrderByDescending(x => x.FechaInicio).ThenByDescending(x => x.CreadoUtc).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(ct) ?? original;
        // Para el alta del primer mes se conserva la tarifa de la fecha de ingreso.
        var fechaTarifa = original.FechaInicio > periodo && original.FechaInicio <= finMes ? original.FechaInicio : periodo;
        var tarifa = await db.TarifasPlan.AsNoTracking().Where(x => x.PlanId == original.PlanId
            && x.VigenciaDesde <= fechaTarifa && (x.VigenciaHasta == null || x.VigenciaHasta >= fechaTarifa))
            .OrderByDescending(x => x.VigenciaDesde).ThenBy(x => x.Id).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("No hay una tarifa vigente del plan original para este período.");
        var neto = ReglasCuota.CalcularImporteMensual(tarifa.PrecioMensual, beneficio.TipoDescuento, beneficio.ValorDescuento);
        var conBeca = beneficio.AplicarBeca(neto, periodo);
        // El alta guarda explícitamente si se eligió media cuota o cuota completa.
        var media = cuota.Descripcion?.StartsWith("Media cuota", StringComparison.OrdinalIgnoreCase) == true;
        var baseCuota = media ? Math.Round(conBeca / 2m, 2, MidpointRounding.AwayFromZero) : conBeca;
        if (descuentoPuntual > baseCuota)
            throw new InvalidOperationException("Los descuentos puntuales registrados superan el nuevo importe base. Revisalos antes de recalcular.");
        var nuevo = baseCuota - descuentoPuntual;
        if (await db.Set<ImputacionPago>().AnyAsync(x => x.CuotaId == cuotaId && x.Pago.AnuladoUtc != null, ct))
            throw new InvalidOperationException("Hay imputaciones vinculadas a pagos anulados. Regularizalas antes de recalcular.");
        var pagado = await db.Set<ImputacionPago>().Where(x => x.CuotaId == cuotaId)
            .SumAsync(x => (decimal?)x.Importe, ct) ?? 0m;
        return (cuota, new RecalculoCuotaDto(cuotaId, bebeId, periodo, beneficio.Id, beneficio.FechaInicio,
            tarifa.PrecioMensual, beneficio.MotivoDescuento, tarifa.PrecioMensual - neto, neto - conBeca,
            media, cuota.Importe, nuevo, pagado, cuota.Estado, cuota.FechaVencimiento, descuentoPuntual));
    }

    // Una cuota mensual requiere una inscripción con turno vigente del ciclo correspondiente.
    // Solo los adelantos manuales de meses futuros admiten ciclos en borrador.
    private static IQueryable<Inscripcion> ConTurnoFacturable(
        IQueryable<Inscripcion> inscripciones, DateOnly periodo, bool permitirBorrador)
        => inscripciones.Where(x => x.Turnos.Any(it =>
            it.Turno.Estado == EstadoTurno.Activo
            && it.Turno.VigenteDesde <= periodo
            && (!it.Turno.VigenteHasta.HasValue || it.Turno.VigenteHasta.Value >= periodo)
            && it.Turno.CicloLectivo != null
            && it.Turno.CicloLectivo.FechaInicio <= periodo
            && it.Turno.CicloLectivo.FechaFin >= periodo
            && (it.Turno.CicloLectivo.Estado == EstadoCicloLectivo.Publicado
                || (permitirBorrador && it.Turno.CicloLectivo.Estado == EstadoCicloLectivo.Borrador))));

    private static bool EsAdelanto(DateOnly periodo)
    {
        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;
        return periodo > new DateOnly(hoy.Year, hoy.Month, 1);
    }

    // Generación manual de uno o varios períodos: todo el lote en una transacción.
    public Task<GeneracionCuotasResultadoDto> GenerarPeriodosAsync(DateOnly inicio, int cantidad,
        Guid? bebeId = null, Guid? usuarioId = null, CancellationToken ct = default)
        => ReintentoTransaccional.EjecutarAsync(() => GenerarPeriodosInternoAsync(inicio, cantidad, bebeId, usuarioId, ct), ct);

    private async Task<GeneracionCuotasResultadoDto> GenerarPeriodosInternoAsync(DateOnly inicio, int cantidad,
        Guid? bebeId, Guid? usuarioId, CancellationToken ct)
    {
        if (cantidad is < 1 or > 12) throw new InvalidOperationException("Seleccioná entre 1 y 12 cuotas.");
        inicio = new DateOnly(inicio.Year, inicio.Month, 1);
        var config = await configuracionService.ObtenerAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var trx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var generadas = 0;
        var existentes = 0;
        var evaluadas = 0;
        var errores = new List<string>();
        var afectados = new HashSet<Guid>();
        for (var n = 0; n < cantidad; n++)
        {
            var periodo = inicio.AddMonths(n);
            var inscripciones = await ConTurnoFacturable(db.Inscripciones.AsNoTracking().Include(x => x.Bebe).Include(x => x.Plan), periodo, EsAdelanto(periodo))
                .Where(x => (!bebeId.HasValue || x.BebeId == bebeId.Value)
                    && x.Estado == EstadoInscripcion.Activa && x.Bebe.Estado == EstadoBebe.Activo
                    && x.FechaInicio <= periodo && (!x.FechaFin.HasValue || x.FechaFin.Value >= periodo))
                .OrderByDescending(x => x.FechaInicio).ThenBy(x => x.Id).ToListAsync(ct);
            var cuotas = await db.Cuotas.AsNoTracking().Where(x => x.Periodo == periodo
                && (!bebeId.HasValue || x.Inscripcion.BebeId == bebeId.Value))
                .Select(x => new { x.Inscripcion.BebeId, x.InscripcionId, x.Estado }).ToListAsync(ct);
            if (inscripciones.Count == 0)
            {
                if (bebeId.HasValue && cuotas.Any(x => x.Estado != EstadoCuota.Anulada)) { existentes++; continue; }
                errores.Add($"{periodo:MM/yyyy}: no hay inscripciones con turno y ciclo lectivo vigentes para el período. Si el natatorio está cerrado, elegí otro mes.");
                continue;
            }
            var tarifas = await db.TarifasPlan.AsNoTracking().Where(x => x.VigenciaDesde <= periodo
                && (!x.VigenciaHasta.HasValue || x.VigenciaHasta.Value >= periodo))
                .OrderByDescending(x => x.VigenciaDesde).ToListAsync(ct);
            foreach (var inscripcion in inscripciones.GroupBy(x => x.BebeId).Select(g => g.First()))
            {
                evaluadas++;
                afectados.Add(inscripcion.BebeId);
                if (cuotas.Any(x => x.BebeId == inscripcion.BebeId && x.Estado != EstadoCuota.Anulada)) { existentes++; continue; }
                if (cuotas.Any(x => x.BebeId == inscripcion.BebeId))
                {
                    if (bebeId.HasValue) errores.Add($"{periodo:MM/yyyy}: existe una cuota anulada. Reactivala desde la cuenta corriente.");
                    else existentes++;
                    continue;
                }
                var tarifa = tarifas.FirstOrDefault(x => x.PlanId == inscripcion.PlanId);
                if (tarifa is null)
                {
                    errores.Add($"{periodo:MM/yyyy}: falta tarifa vigente para {inscripcion.Bebe.Apellido}, {inscripcion.Bebe.Nombre} (plan {inscripcion.Plan.Nombre}).");
                    continue;
                }
                var importe = inscripcion.AplicarBeca(ReglasCuota.CalcularImporteMensual(tarifa.PrecioMensual, inscripcion.TipoDescuento, inscripcion.ValorDescuento), periodo);
                var vence = new DateOnly(periodo.Year, periodo.Month, Math.Min(config.DiaVencimientoCuota, DateTime.DaysInMonth(periodo.Year, periodo.Month)));
                db.Cuotas.Add(new Cuota { Id = Guid.NewGuid(), InscripcionId = inscripcion.Id, Periodo = periodo,
                    FechaVencimiento = vence, Importe = importe, Estado = importe == 0m ? EstadoCuota.Pagada :
                    vence < BebesNadadores.Domain.Common.FechaArgentina.Hoy ? EstadoCuota.Vencida : EstadoCuota.Pendiente,
                    Descripcion = $"Cuota mensual {periodo:MM/yyyy} (generada manualmente)", CreadoPorUsuarioId = usuarioId });
                generadas++;
            }
        }
        if (errores.Count > 0) throw new InvalidOperationException("No se generó ninguna cuota. Primero configurá las tarifas del nuevo período o ciclo lectivo y revisá las inscripciones. " + string.Join(" | ", errores.Take(8)));
        await db.SaveChangesAsync(ct);
        await trx.CommitAsync(ct);
        var advertencias = new List<string>();
        foreach (var id in afectados)
        {
            try { await pagoService.AplicarSaldosAFavorAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { advertencias.Add($"Cuotas generadas; no se pudo aplicar saldo a favor de {id}: {ex.Message}"); }
        }
        return new GeneracionCuotasResultadoDto(inicio, evaluadas, generadas, existentes, 0, advertencias);
    }

    // =========================================================
    // CUOTA INDIVIDUAL PARA COBRO ADELANTADO
    // =========================================================

    public Task<GeneracionCuotaIndividualDto> GenerarParaBebeAsync(
        Guid bebeId, DateOnly periodo, Guid usuarioId, CancellationToken ct = default)
        => ReintentoTransaccional.EjecutarAsync(
            () => GenerarParaBebeInternoAsync(bebeId, periodo, usuarioId, ct), ct);

    private async Task<GeneracionCuotaIndividualDto> GenerarParaBebeInternoAsync(
        Guid bebeId, DateOnly periodo, Guid usuarioId, CancellationToken ct)
    {
        if (bebeId == Guid.Empty || usuarioId == Guid.Empty)
            throw new InvalidOperationException("No se pudo identificar al bebé o al usuario.");
        periodo = new DateOnly(periodo.Year, periodo.Month, 1);
        var config = await configuracionService.ObtenerAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var trx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);

        var existente = await db.Cuotas.AsNoTracking()
            .Where(x => x.Inscripcion.BebeId == bebeId && x.Periodo == periodo)
            .OrderBy(x => x.Estado == EstadoCuota.Anulada)
            .FirstOrDefaultAsync(ct);
        if (existente is not null)
        {
            if (existente.Estado == EstadoCuota.Anulada)
                throw new InvalidOperationException("Existe una cuota anulada para este período. Reactivala desde la cuenta corriente; no se creará otra.");
            await trx.CommitAsync(ct);
            return new GeneracionCuotaIndividualDto(existente.Id, periodo, existente.Importe, true);
        }

        var inscripcion = await ConTurnoFacturable(db.Inscripciones.AsNoTracking().Include(x => x.Bebe), periodo, EsAdelanto(periodo))
            .Where(x => x.BebeId == bebeId
                && x.Estado == EstadoInscripcion.Activa
                && x.Bebe.Estado == EstadoBebe.Activo
                && x.FechaInicio <= periodo
                && (!x.FechaFin.HasValue || x.FechaFin.Value >= periodo))
            .OrderByDescending(x => x.FechaInicio).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("El bebé no tiene una inscripción activa con turno y ciclo lectivo vigentes para el mes elegido.");

        var tarifa = await db.TarifasPlan.AsNoTracking()
            .Where(x => x.PlanId == inscripcion.PlanId
                && x.VigenciaDesde <= periodo
                && (!x.VigenciaHasta.HasValue || x.VigenciaHasta.Value >= periodo))
            .OrderByDescending(x => x.VigenciaDesde).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("No hay una tarifa vigente para el plan en ese período.");
        var importe = inscripcion.AplicarBeca(ReglasCuota.CalcularImporteMensual(
            tarifa.PrecioMensual, inscripcion.TipoDescuento, inscripcion.ValorDescuento), periodo);
        var vence = new DateOnly(periodo.Year, periodo.Month, Math.Min(config.DiaVencimientoCuota, DateTime.DaysInMonth(periodo.Year, periodo.Month)));
        var cuota = new Cuota
        {
            InscripcionId = inscripcion.Id,
            Periodo = periodo,
            FechaVencimiento = vence,
            Importe = importe,
            Estado = importe == 0m ? EstadoCuota.Pagada
                : vence < BebesNadadores.Domain.Common.FechaArgentina.Hoy
                    ? EstadoCuota.Vencida : EstadoCuota.Pendiente,
            Descripcion = $"Cuota mensual {periodo:MM/yyyy} (generada manualmente)",
            CreadoPorUsuarioId = usuarioId
        };
        db.Cuotas.Add(cuota);
        await db.SaveChangesAsync(ct);
        await trx.CommitAsync(ct);
        // Aplicación posterior al commit. Si falla, la cuota YA está creada:
        // informamos la advertencia sin hacer creer que falló la generación.
        string? advertencia = null;
        try { await pagoService.AplicarSaldosAFavorAsync(bebeId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            advertencia = "La cuota se generó, pero no se pudo aplicar el saldo a favor. "
                + "Revisá la cuenta corriente antes de registrar otro cobro. " + ex.Message;
        }
        return new GeneracionCuotaIndividualDto(cuota.Id, periodo, importe, false, advertencia);
    }

    // =========================================================
    // GENERAR
    // =========================================================

    public Task<GeneracionCuotasResultadoDto> GenerarAsync(
        DateOnly periodo,
        CancellationToken ct = default)
    {
        return ReintentoTransaccional.EjecutarAsync(
            () => GenerarInternoAsync(
                periodo,
                ct),
            ct);
    }


    private async Task<GeneracionCuotasResultadoDto> GenerarInternoAsync(
        DateOnly periodo,
        CancellationToken ct = default
    )
    {
        /*
         * Normalizamos siempre al primer día.
         *
         * 18/11/2026
         *      ↓
         * 01/11/2026
         */
        periodo = new DateOnly(periodo.Year, periodo.Month, 1);
        var configuracion = await configuracionService.ObtenerAsync(ct);

        var fechaVencimiento = new DateOnly(
            periodo.Year,
            periodo.Month,
            Math.Min(configuracion.DiaVencimientoCuota, DateTime.DaysInMonth(periodo.Year, periodo.Month))
        );

        var hoy = BebesNadadores.Domain.Common.FechaArgentina.Hoy;

        var advertencias = new List<string>();

        var bebeIdsParaAplicarSaldo = new HashSet<Guid>();

        var generadas = 0;

        var yaExistentes = 0;

        var sinTarifa = 0;

        var evaluadas = 0;

        await using var db = await factory.CreateDbContextAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable,
            ct
        );

        // Sin try/catch con Rollback manual: si la transacción ya está
        // abortada, el Rollback explota y tapa el error real. El
        // "await using" hace el rollback solo.
        // =====================================================
        // INSCRIPCIONES QUE CORRESPONDEN AL PERÍODO
        // =====================================================

        /*
         * La inscripción tiene que existir al comenzar
         * el mes.
         *
         * Esto es importante para cambios de plan:
         *
         * Plan A hasta 14/10
         * Plan B desde 15/10
         *
         * Octubre pertenece al Plan A.
         * Noviembre pertenece al Plan B.
         */

        var candidatas = await ConTurnoFacturable(
                db.Inscripciones.AsNoTracking().Include(x => x.Bebe), periodo, false)
            .Where(x => x.FechaInicio <= periodo
                && (!x.FechaFin.HasValue || x.FechaFin.Value >= periodo)
                && x.Estado == EstadoInscripcion.Activa
                && x.Bebe.Estado == EstadoBebe.Activo)
            .OrderByDescending(x => x.FechaInicio).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var inscripciones = candidatas.GroupBy(x => x.BebeId).Select(g => g.First()).ToList();

        evaluadas = inscripciones.Count;

        if (inscripciones.Count == 0)
        {
            await transaction.CommitAsync(ct);

            return new GeneracionCuotasResultadoDto(periodo, 0, 0, 0, 0, []);
        }

        // =====================================================
        // CUOTAS YA EXISTENTES
        // =====================================================

        var bebeIds = inscripciones.Select(x => x.BebeId).ToList();
        // Incluye anuladas: reactivar es una decisión administrativa, no automática.
        var cuotasDelPeriodo = await db.Cuotas.AsNoTracking()
            .Where(x => x.Periodo == periodo && bebeIds.Contains(x.Inscripcion.BebeId))
            .Select(x => new { x.Inscripcion.BebeId, x.Estado }).ToListAsync(ct);
        var bebesConCuota = cuotasDelPeriodo.Select(x => x.BebeId).ToHashSet();
        var bebesConCuotaVigente = cuotasDelPeriodo
            .Where(x => x.Estado != EstadoCuota.Anulada).Select(x => x.BebeId).ToHashSet();

        // =====================================================
        // TARIFAS VIGENTES
        // =====================================================

        var planIds = inscripciones.Select(x => x.PlanId).Distinct().ToList();

        var tarifas = await db
            .TarifasPlan.AsNoTracking()
            .Where(x =>
                planIds.Contains(x.PlanId)
                && x.VigenciaDesde <= periodo
                && (!x.VigenciaHasta.HasValue || x.VigenciaHasta.Value >= periodo)
            )
            .OrderByDescending(x => x.VigenciaDesde)
            .ToListAsync(ct);

        // Validar todas las tarifas antes de generar: no dejar un lote parcial.
        var sinTarifaInscripciones = inscripciones.Where(x => !bebesConCuota.Contains(x.BebeId)
            && !tarifas.Any(t => t.PlanId == x.PlanId)).ToList();
        if (sinTarifaInscripciones.Count > 0)
        {
            foreach (var i in sinTarifaInscripciones)
                advertencias.Add($"{i.Bebe.Apellido}, {i.Bebe.Nombre}: falta tarifa vigente para {periodo:MM/yyyy}.");
            advertencias.Insert(0, "Generación automática omitida: configurá todas las tarifas vigentes antes de reintentar.");
            await transaction.CommitAsync(ct);
            return new GeneracionCuotasResultadoDto(periodo, evaluadas, 0,
                inscripciones.Count(x => bebesConCuota.Contains(x.BebeId)), sinTarifaInscripciones.Count, advertencias);
        }

        // =====================================================
        // GENERAR
        // =====================================================

        foreach (var inscripcion in inscripciones)
        {
            // ---------------------------------------------
            // YA EXISTE
            // ---------------------------------------------

            if (bebesConCuota.Contains(inscripcion.BebeId))
            {
                yaExistentes++;

                /*
                 * Aunque ya exista la cuota,
                 * igualmente queremos que al llegar
                 * al período se intente aplicar
                 * cualquier saldo a favor.
                 */
                if (bebesConCuotaVigente.Contains(inscripcion.BebeId))
                    bebeIdsParaAplicarSaldo.Add(inscripcion.BebeId);

                continue;
            }

            // ---------------------------------------------
            // TARIFA DEL PLAN
            // ---------------------------------------------

            var tarifa = tarifas
                .Where(x => x.PlanId == inscripcion.PlanId)
                .OrderByDescending(x => x.VigenciaDesde)
                .FirstOrDefault();

            if (tarifa is null)
            {
                sinTarifa++;

                advertencias.Add(
                    $"{inscripcion.Bebe.Apellido}, "
                        + $"{inscripcion.Bebe.Nombre}: "
                        + $"el plan no posee tarifa vigente "
                        + $"para {periodo:MM/yyyy}."
                );

                continue;
            }

            // ---------------------------------------------
            // IMPORTE
            // ---------------------------------------------

            var importe = inscripcion.AplicarBeca(CalcularImporte(
                tarifa.PrecioMensual,
                inscripcion.TipoDescuento,
                inscripcion.ValorDescuento
            ), periodo);

            // ---------------------------------------------
            // ESTADO INICIAL
            // ---------------------------------------------

            var estado = importe == 0m ? EstadoCuota.Pagada
                : fechaVencimiento < hoy ? EstadoCuota.Vencida : EstadoCuota.Pendiente;

            // ---------------------------------------------
            // CUOTA
            // ---------------------------------------------

            var cuota = new Cuota
            {
                Id = Guid.NewGuid(),

                InscripcionId = inscripcion.Id,

                Periodo = periodo,

                FechaVencimiento = fechaVencimiento,

                Importe = importe,

                Estado = estado,

                Descripcion = $"Cuota mensual " + $"{periodo:MM/yyyy}",
            };

            db.Cuotas.Add(cuota);

            /*
             * También la agregamos al HashSet
             * en memoria para evitar duplicados
             * dentro de la misma ejecución.
             */
            bebesConCuota.Add(inscripcion.BebeId);

            bebeIdsParaAplicarSaldo.Add(inscripcion.BebeId);

            generadas++;
        }

        await db.SaveChangesAsync(ct);

        await transaction.CommitAsync(ct);


        // Solo aplicar saldos a favor a alumnos evaluados con cuota no anulada
        // o recién generada. No tocar cuentas ajenas al período automático.

        // =========================================================
        // SALDOS A FAVOR
        // =========================================================

        /*
         * PagoService toma pagos anteriores
         * que tengan importe no imputado
         * y los aplica a cuotas disponibles.
         *
         * Se hace después del commit porque
         * PagoService utiliza su propio DbContext.
         */

        foreach (var bebeId in bebeIdsParaAplicarSaldo)
        {
            try
            {
                await pagoService.AplicarSaldosAFavorAsync(bebeId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                /*
                 * La generación de la cuota ya fue
                 * confirmada en la base.
                 *
                 * Si falla la imputación automática
                 * no eliminamos la cuota.
                 */

                advertencias.Add(
                    $"No se pudo aplicar automáticamente "
                        + $"el saldo a favor del bebé "
                        + $"{bebeId}: {ex.Message}"
                );
            }
        }

        return new GeneracionCuotasResultadoDto(
            periodo,
            evaluadas,
            generadas,
            yaExistentes,
            sinTarifa,
            advertencias
        );
    }

    // =========================================================
    // IMPORTE
    // =========================================================

    private static decimal CalcularImporte(
        decimal tarifa,
        TipoDescuento? tipoDescuento,
        decimal? valorDescuento
    )
    {
        // Misma cuenta que el alta y la reinscripción.
        return ReglasCuota.CalcularImporteMensual(tarifa, tipoDescuento, valorDescuento);
    }
}
