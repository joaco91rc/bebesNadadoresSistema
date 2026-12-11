using BebesNadadores.Application.Cuotas.Dtos;

namespace BebesNadadores.Application.Cuotas;

public interface IGeneradorCuotasService
{
    Task<RecalculoCuotaDto> PrevisualizarRecalculoAsync(Guid bebeId, Guid cuotaId, CancellationToken ct = default);
    Task AplicarRecalculoAsync(RecalculoCuotaDto esperado, Guid usuarioId, CancellationToken ct = default);

    Task<GeneracionCuotaIndividualDto> GenerarParaBebeAsync(
        Guid bebeId,
        DateOnly periodo,
        Guid usuarioId,
        CancellationToken ct = default);

    Task<GeneracionCuotasResultadoDto> GenerarPeriodosAsync(DateOnly inicio, int cantidad,
        Guid? bebeId = null, Guid? usuarioId = null, CancellationToken ct = default);

    Task<GeneracionCuotasResultadoDto> GenerarAsync(
        DateOnly periodo,
        CancellationToken ct = default);
}