using BebesNadadores.Domain.Enums;

namespace BebesNadadores.Application.Bebes.Dtos;

public sealed record InscripcionRestaurableDto(Guid Id, string Plan, DateOnly Desde, DateOnly? Hasta,
    EstadoInscripcion EstadoRestaurado, IReadOnlyList<string> Turnos, bool EsHistorica,
    DateTimeOffset? ModificadoUtc);

public sealed record SeleccionRestauracionDto(Guid Id, DateTimeOffset? ModificadoUtc);
