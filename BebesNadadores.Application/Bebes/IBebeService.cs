using BebesNadadores.Application.Bebes.Dtos;

namespace BebesNadadores.Application.Bebes;

public interface IBebeService
{
    Task<IReadOnlyList<BebeDto>> ListarAsync(
        bool incluirBajas = false,
        CancellationToken ct = default);


    Task<BebeDto?> ObtenerAsync(
        Guid id,
        CancellationToken ct = default);


    Task<Guid> CrearAsync(
        GuardarBebeDto dto,
        CancellationToken ct = default);


    Task ActualizarAsync(
        Guid id,
        GuardarBebeDto dto,
        CancellationToken ct = default);


    Task DarDeBajaAsync(
        Guid id,
        DarDeBajaBebeDto dto,
        CancellationToken ct = default);


    // null: puede eliminarse físicamente; de lo contrario explica qué historial conservar.
    Task<string?> MotivoConservarHistorialAsync(Guid id, CancellationToken ct = default);

    // true: eliminado físicamente; false: baja lógica. Revalida lo confirmado en pantalla.
    Task<bool> EliminarODarDeBajaAsync(Guid id, DarDeBajaBebeDto dto,
        bool confirmarBorradoFisico, CancellationToken ct = default);

    Task ReactivarAsync(
        Guid id,
        CancellationToken ct = default);


    Task<IReadOnlyList<InscripcionRestaurableDto>> ListarInscripcionesRestaurablesAsync(
        Guid id, CancellationToken ct = default);

    Task ReactivarConInscripcionesAsync(Guid id, IReadOnlyList<SeleccionRestauracionDto> seleccion,
        Guid usuarioId, CancellationToken ct = default);

    Task<IReadOnlyList<CumpleaniosBebeDto>>
        ObtenerCumpleaniosMesAsync(
            int anio,
            int mes,
            CancellationToken ct = default);
}