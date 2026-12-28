using BebesNadadores.Application.Bebes.Dtos;

namespace BebesNadadores.Application.Bebes;

public interface IBebeLegajoService
{
    Task<BebeLegajoDto?> ObtenerAsync(
        Guid bebeId,
        CancellationToken ct = default);

    Task<string?> ActualizarObservacionesAsync(
        Guid bebeId, string? observaciones, string? observacionesAnteriores,
        Guid usuarioId, CancellationToken ct = default);
}