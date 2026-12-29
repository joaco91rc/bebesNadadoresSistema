namespace BebesNadadores.Web.Services.Facturas;

public sealed record PagoConciliacionFactura(Guid Id, Guid BebeId, string Alumno, DateOnly Fecha,
    decimal Importe, string Medio, bool Anulado, string? Reserva, string Periodos,
    string? UsadoEn, bool Vinculado)
{
    public bool Disponible => !Anulado && Importe > 0 && UsadoEn is null;
}

public sealed record AlumnoConciliacionFactura(Guid Id, string Nombre, bool Activo);

public sealed record VistaConciliacionFactura(List<PagoConciliacionFactura> Pagos, List<Guid> Sugerencia, List<AlumnoConciliacionFactura> Alumnos, List<Guid> Asociados, decimal Descuento, string? MotivoDescuento, bool SumarDescuento);

public static class ConciliacionManualFactura
{
    // Sólo sugerencia: pagos registrados en el mes de emisión (también posteriores al día).
    // Nunca guarda ni autoriza un envío. Si hay ambigüedad, dejar elegir al operador.
    public static List<Guid> Sugerir(IReadOnlyList<PagoConciliacionFactura> pagos, DateOnly fecha,
        decimal importe, IEnumerable<Guid> alumnos)
    {
        var ids = alumnos.ToHashSet();
        var candidatos = pagos.Where(p => ids.Contains(p.BebeId) && p.Disponible && p.Fecha.Year == fecha.Year &&
            p.Fecha.Month == fecha.Month && p.Importe <= importe)
            .Select(p => new PagoFiscalCandidato(p.Id, p.BebeId, p.Importe)).ToList();
        var unica = ConciliadorFacturas.BuscarUnica(candidatos, importe);
        return unica != null && unica.Select(p => p.BebeId).ToHashSet().SetEquals(alumnos)
            ? unica.Select(p => p.Id).ToList() : [];
    }

    public static string? Validar(IReadOnlyList<PagoConciliacionFactura> pagos, decimal importe,
        IEnumerable<Guid> alumnos, decimal descuento = 0, string? motivoDescuento = null, bool sumarDescuento = false)
    {
        if (pagos.Count == 0) return "Seleccioná al menos un pago.";
        if (pagos.Any(p => !p.Disponible)) return "Hay pagos anulados, inválidos o ya utilizados en otra factura.";
        if (pagos.Select(p => p.Id).Distinct().Count() != pagos.Count) return "Hay pagos repetidos.";
        var diferencia = ValidarImporte(pagos.Sum(p => p.Importe), importe, descuento, motivoDescuento, sumarDescuento);
        if (diferencia != null) return diferencia;
        if (!pagos.Select(p => p.BebeId).ToHashSet().SetEquals(alumnos))
            return "Los pagos deben corresponder a todos y únicamente los alumnos incluidos en la factura.";
        return null;
    }

    public static string? ValidarImporte(decimal totalPagos, decimal importeFactura,
        decimal descuento, string? motivoDescuento, bool sumarDescuento = false)
    {
        if (descuento < 0 || descuento > 9999999999999999.99m || decimal.Round(descuento, 2) != descuento)
            return "El descuento debe ser positivo o cero, con hasta dos decimales.";
        if (descuento > 0 && (string.IsNullOrWhiteSpace(motivoDescuento) || motivoDescuento.Trim().Length > 300))
            return "Ingresá el motivo del descuento adicional (hasta 300 caracteres).";
        if (importeFactura <= 0 || totalPagos <= 0 || (!sumarDescuento && descuento >= totalPagos))
            return "El importe conciliado y los pagos deben ser mayores a cero; al restar, el descuento debe ser menor al total de pagos.";
        // El descuento es evidencia de una diferencia justificada, no un pago ficticio.
        if (sumarDescuento ? importeFactura - descuento != totalPagos : totalPagos - descuento != importeFactura)
            return sumarDescuento
                ? "La suma de los pagos más el ajuste por descuento debe coincidir exactamente con el importe de la factura."
                : "La suma de los pagos menos el descuento adicional debe coincidir exactamente con el importe de la factura.";
        return null;
    }
}
