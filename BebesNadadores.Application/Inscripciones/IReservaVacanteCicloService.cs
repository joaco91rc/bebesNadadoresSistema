using BebesNadadores.Domain.Enums;
using BebesNadadores.Application.Cuotas;

namespace BebesNadadores.Application.Inscripciones;

/// <summary>
/// Si CobrarAhora es false, sólo se aparta el lugar. No se crea un Pago.
/// El valor predeterminado true conserva la compatibilidad con llamadas anteriores.
/// </summary>
public sealed record RegistrarReservaVacanteDto(
    Guid BebeId, Guid CicloLectivoId, Guid TurnoId,
    MedioPago MedioPago, Guid? CuentaBancariaId, Guid UsuarioId,
    bool CobrarAhora = true, NuevoBebeReservaDto? NuevoBebe = null, decimal? ImporteNuevoIngreso = null,
    TipoDescuento? TipoDescuento = null, decimal? ValorDescuento = null);

/// <summary>Alta básica sin inscripción ni cuota del ciclo actual.</summary>
public sealed record NuevoBebeReservaDto(
    string Nombre, string Apellido, DateOnly FechaNacimiento, Sexo Sexo, string? Dni,
    string NombreResponsable, string ApellidoResponsable, string? DniResponsable,
    RelacionResponsable Relacion, string Telefono, string? Email);

public sealed record ReservaVacanteItemDto(
    Guid Id, Guid BebeId, string Bebe, int Anio, Guid TurnoId,
    string Turno, decimal Importe, EstadoReservaVacanteCiclo Estado,
    DateTimeOffset FechaReservaUtc, Guid? PagoId,
    Guid? InscripcionId = null, DateTimeOffset? FechaFormalizacionUtc = null,
    DateTimeOffset? FechaPagoUtc = null, bool EsIngresoNuevo = false,
    TipoDescuento? TipoDescuento = null, decimal? ValorDescuento = null)
{
    // Los motivos se calculan con el ciclo, turno y alumno reales desde el servicio.
    // El estado por sí solo no alcanza para mostrar acciones operativas.
    public string? MotivoNoCobrar { get; init; }
    public string? MotivoNoLiberar { get; init; }
    public bool PuedeCobrar => Estado != EstadoReservaVacanteCiclo.Cancelada
        && !PagoId.HasValue && MotivoNoCobrar is null;
    public bool PuedeLiberar => Estado != EstadoReservaVacanteCiclo.Cancelada
        && !PagoId.HasValue && !InscripcionId.HasValue && MotivoNoLiberar is null;
}

/// <summary>Reglas compartidas entre el listado y la validación transaccional.</summary>
public static class ReglasAccionesReservaVacante
{
    public static string? MotivoNoCobrar(EstadoReservaVacanteCiclo estado, bool tienePago,
        bool tieneInscripcion, EstadoCicloLectivo estadoCiclo, DateOnly hoy, DateOnly inicio,
        bool alumnoActivo, bool turnoVigente)
    {
        if (estado == EstadoReservaVacanteCiclo.Cancelada) return "No se puede cobrar una reserva cancelada.";
        if (tienePago) return "La reserva ya está pagada. No se registró otro cobro.";
        if (!alumnoActivo) return "El alumno está inactivo.";
        if (estadoCiclo == EstadoCicloLectivo.Cerrado || (hoy >= inicio && !tieneInscripcion))
            return "El ciclo está cerrado o ya comenzó sin inscripción asociada. Revisá el cobro manualmente.";
        if (!turnoVigente) return "El turno de la reserva ya no está vigente.";
        return null;
    }

    public static string? MotivoNoLiberar(EstadoReservaVacanteCiclo estado, bool tienePago,
        bool tieneInscripcion, EstadoCicloLectivo estadoCiclo, DateOnly hoy, DateOnly inicio)
    {
        if (estado == EstadoReservaVacanteCiclo.Cancelada) return "La reserva ya está cancelada.";
        if (tieneInscripcion) return "La reserva tiene una inscripción asociada. Gestioná la baja desde la inscripción.";
        if (tienePago) return "Primero anulá el pago de la reserva; después podrás liberar el lugar.";
        if (estadoCiclo == EstadoCicloLectivo.Cerrado || hoy >= inicio)
            return "El ciclo está cerrado o ya comenzó. No se puede liberar desde este formulario.";
        return null;
    }
}

/// <summary>Evaluación de una reserva antes de crear su inscripción al ciclo.</summary>
public sealed record ReservaFormalizacionItemDto(
    Guid ReservaId, string Bebe, string Turno, decimal Anticipo,
    bool YaAsociada, bool PuedeAsociarse, string Observacion);

public sealed record FormalizacionCicloResultadoDto(
    int Asociadas, int YaAsociadas, int Omitidas, IReadOnlyList<string> Advertencias);

/// <summary>
/// Disponibilidad real de cada turno al inicio del ciclo indicado.
/// Una reserva impaga también ocupa un lugar. El campo ReservasPendientes significa
/// «reservas aún no asociadas a inscripción» (pagadas o impagas).
/// </summary>
public sealed record DisponibilidadTurnoCicloDto(
    Guid TurnoId, Guid NivelId, string Nivel, int NivelOrden,
    string Turno, DiaSemana Dia, TimeOnly Hora,
    int CupoTotal, int InscripcionesDirectas, int InscripcionesAsociadas,
    int ReservasPendientes, int Ocupados, int Disponibles);

/// <summary>Importes predeterminados de renovación e ingreso nuevo; ambos admiten anticipo manual.</summary>
public static class ImportesReservaVacante
{
    public const decimal Renovacion = 40000m;
    public static decimal CalcularIngreso(decimal tarifa, TipoDescuento? tipo, decimal? valor)
    {
        Validar(tarifa);
        if (tipo.HasValue != valor.HasValue)
            throw new InvalidOperationException("Completá el tipo y valor del descuento por hermano.");
        if (tipo.HasValue && (!Enum.IsDefined(tipo.Value) || valor!.Value <= 0m
            || decimal.Round(valor.Value, 2) != valor.Value
            || (tipo.Value == TipoDescuento.Porcentaje && valor.Value >= 100m)
            || (tipo.Value == TipoDescuento.MontoFijo && valor.Value >= tarifa)))
            throw new InvalidOperationException("El descuento debe ser positivo y menor a la cuota completa.");
        return Validar(ReglasCuota.CalcularImporteMensual(tarifa, tipo, valor));
    }
    public static decimal Validar(decimal importe)
    {
        if (importe <= 0m || importe > 9999999999999999.99m || decimal.Round(importe, 2) != importe)
            throw new InvalidOperationException("Ingresá un importe positivo válido, con hasta dos decimales.");
        return importe;
    }
}

public interface IReservaVacanteCicloService
{
    Task<IReadOnlyList<DisponibilidadTurnoCicloDto>> ObtenerDisponibilidadAsync(
        Guid cicloLectivoId, CancellationToken ct = default);

    Task<decimal?> ObtenerTarifaIngresoAsync(Guid cicloLectivoId, CancellationToken ct = default);

    Task<Guid> RegistrarAsync(RegistrarReservaVacanteDto datos, CancellationToken ct = default);

    /// <summary>Registrar el cobro de una reserva ya existente, sin reservar otro lugar.</summary>
    Task<Guid> CobrarPendienteAsync(
        Guid reservaId, MedioPago medioPago, Guid? cuentaBancariaId, Guid usuarioId,
        CancellationToken ct = default, decimal? importeNuevoIngreso = null);

    /// <summary>Cancela únicamente reservas impagas no formalizadas, liberando el cupo.</summary>
    Task CancelarPendienteAsync(
        Guid reservaId, Guid usuarioId, CancellationToken ct = default);

    Task<IReadOnlyList<ReservaVacanteItemDto>> ListarAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ReservaFormalizacionItemDto>> PrevisualizarFormalizacionAsync(
        Guid cicloLectivoId, CancellationToken ct = default);
    Task<FormalizacionCicloResultadoDto> FormalizarInscripcionesAsync(
        Guid cicloLectivoId, Guid usuarioId, CancellationToken ct = default);
    Task CambiarTurnoAsync(Guid reservaId, Guid turnoDestinoId, Guid usuarioId,
        CancellationToken ct = default);
}
