using BebesNadadores.Domain.Enums;

namespace BebesNadadores.Application.Cuotas.Dtos;

public sealed record RecalculoCuotaDto(Guid CuotaId, Guid BebeId, DateOnly Periodo,
    Guid InscripcionDescuentoId, DateOnly InicioInscripcionDescuento, decimal Tarifa,
    string? MotivoDescuento, decimal Descuento, decimal ImporteBeca, bool MediaCuota,
    decimal ImporteAnterior, decimal ImporteNuevo, decimal Pagado, EstadoCuota EstadoAnterior,
    DateOnly FechaVencimiento, decimal DescuentoPuntual = 0m)
{
    public decimal SaldoNuevo => Math.Max(0m, ImporteNuevo - Pagado);
    public bool PermiteAplicar => ImporteNuevo >= Pagado && ImporteNuevo != ImporteAnterior;
}
