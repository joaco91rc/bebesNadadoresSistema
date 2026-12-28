using BebesNadadores.Domain.Common;
using BebesNadadores.Domain.Enums;
using BebesNadadores.Domain.Entities;

namespace BebesNadadores.Domain.Entities;

public class Inscripcion : EntidadAuditable
{
    public Guid BebeId { get; set; }
    public Bebe Bebe { get; set; } = null!;

    public Guid PlanId { get; set; }
    public Plan Plan { get; set; } = null!;

    public DateOnly FechaInicio { get; set; }
    public DateOnly? FechaFin { get; set; }

    public EstadoInscripcion Estado { get; set; } = EstadoInscripcion.Activa;

    // Estado y fin exactos antes de una baja lógica del bebé.
    public EstadoInscripcion? EstadoAntesBaja { get; set; }
    public DateOnly? FechaFinAntesBaja { get; set; }
    public DateTimeOffset? BajaRegistradaUtc { get; set; }
    public MedioPago MedioPagoPreferido { get; set; } = MedioPago.Transferencia;

    public string? Observaciones { get; set; }

    public ICollection<InscripcionTurno> Turnos { get; set; } = new List<InscripcionTurno>();
    public ICollection<Cuota> Cuotas { get; set; } = new List<Cuota>();

    public int BecaPorcentaje { get; set; }
    public DateOnly? BecaDesde { get; set; }
    public DateOnly? BecaHasta { get; set; }
    public string? BecaMotivo { get; set; }
    public bool BecaActiva { get; set; }

    public decimal AplicarBeca(decimal importe, DateOnly periodo) =>
        BecaActiva && BecaDesde.HasValue && BecaDesde.Value <= periodo && (!BecaHasta.HasValue || BecaHasta.Value >= periodo)
            ? Math.Round(importe * (100 - Math.Clamp(BecaPorcentaje, 0, 100)) / 100m, 2, MidpointRounding.AwayFromZero) : importe;

    public TipoDescuento? TipoDescuento { get; set; }

public decimal? ValorDescuento { get; set; }

public string? MotivoDescuento { get; set; }

public ICollection<ReservaSesionClase> ReservasSesiones { get; set; }
    = new List<ReservaSesionClase>();

    /*
     * Arrancó a mitad de mes (desde el día 15): pagó media cuota
     * y le corresponde un recupero de regalo (ver ReglasCuota).
     * El recupero lo crea GeneradorRecuperosInicioMitadMes.
     */
    public bool BonificaRecuperoInicio { get; set; }
}
