using BebesNadadores.Domain.Enums;

namespace BebesNadadores.Application.AptosMedicos.Dtos;

public sealed class GuardarAptoMedicoDto
{
    public Guid BebeId { get; set; }

    // Si se indica, se corrige este registro en lugar de crear otro.
    public Guid? AptoMedicoId { get; set; }

    public DateOnly FechaRevision { get; set; }

    public DateOnly VigenciaHasta { get; set; }

    public ResultadoAptoMedico Resultado { get; set; }

    public string? Observaciones { get; set; }
}