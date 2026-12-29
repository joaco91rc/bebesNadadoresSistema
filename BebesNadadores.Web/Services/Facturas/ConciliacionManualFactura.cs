namespace BebesNadadores.Web.Services.Facturas;

public sealed record PagoConciliacionFactura(Guid Id, Guid BebeId, string Alumno, DateOnly Fecha,
    decimal Importe, string Medio, bool Anulado, string? Reserva, string Periodos,
    string? UsadoEn, bool Vinculado)
{
    public bool Disponible => !Anulado && Importe > 0 && UsadoEn is null;
}

public sealed record VistaConciliacionFactura(List<PagoConciliacionFactura> Pagos, List<Guid> Sugerencia);

public static class ConciliacionManualFactura
{
    // Sólo sugerencia: pagos registrados en el mes de emisión (también posteriores al día).
    // Nunca guarda ni autoriza un envío. Si hay ambigüedad, dejar elegir al operador.
    public static List<Guid> Sugerir(IReadOnlyList<PagoConciliacionFactura> pagos, DateOnly fecha,
        decimal importe, IEnumerable<Guid> alumnos)
    {
        var candidatos = pagos.Where(p => p.Disponible && p.Fecha.Year == fecha.Year &&
            p.Fecha.Month == fecha.Month && p.Importe <= importe)
            .Select(p => new PagoFiscalCandidato(p.Id, p.BebeId, p.Importe)).ToList();
        var unica = ConciliadorFacturas.BuscarUnica(candidatos, importe);
        return unica != null && unica.Select(p => p.BebeId).ToHashSet().SetEquals(alumnos)
            ? unica.Select(p => p.Id).ToList() : [];
    }

    public static string? Validar(IReadOnlyList<PagoConciliacionFactura> pagos, decimal importe,
        IEnumerable<Guid> alumnos)
    {
        if (pagos.Count == 0) return "Seleccioná al menos un pago.";
        if (pagos.Any(p => !p.Disponible)) return "Hay pagos anulados, inválidos o ya utilizados en otra factura.";
        if (pagos.Select(p => p.Id).Distinct().Count() != pagos.Count) return "Hay pagos repetidos.";
        if (importe <= 0 || pagos.Sum(p => p.Importe) != importe)
            return "La suma de los pagos debe coincidir exactamente con el importe de la factura.";
        if (!pagos.Select(p => p.BebeId).ToHashSet().SetEquals(alumnos))
            return "Los pagos deben corresponder a todos y únicamente los alumnos incluidos en la factura.";
        return null;
    }
}
