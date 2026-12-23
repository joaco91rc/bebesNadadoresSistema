namespace BebesNadadores.Application.Cuotas;

/// <summary>Cómo se cobra la primera cuota ya calculada, independientemente de si es media o completa.</summary>
public enum ModalidadPagoInicial
{
    Pendiente = 0,
    Total = 1,
    Parcial = 2
}

/// <summary>Reglas compartidas por el alta, el resumen de la interfaz y la validación del servidor.</summary>
public static class ReglasPagoInicial
{
    public static decimal CalcularPrimeraCuota(decimal importeMensual, bool mediaCuota)
        => Math.Round(mediaCuota ? importeMensual / 2m : importeMensual, 2,
            MidpointRounding.AwayFromZero);

    public static decimal CalcularImporteCobro(
        decimal primeraCuota,
        bool mediaCuota,
        ModalidadPagoInicial? modalidad,
        decimal? importeParcial,
        bool registrarPagoLegado = false)
    {
        if (primeraCuota <= 0m)
            throw new InvalidOperationException("El importe final de la primera cuota debe ser mayor a cero.");

        // Compatibilidad con llamadas anteriores: sólo el alta nueva envía un modo explícito.
        if (!modalidad.HasValue)
        {
            if (!registrarPagoLegado) return 0m;
            return mediaCuota ? primeraCuota : Math.Round(primeraCuota / 2m, 2,
                MidpointRounding.AwayFromZero);
        }

        switch (modalidad.Value)
        {
            case ModalidadPagoInicial.Pendiente:
                return 0m;
            case ModalidadPagoInicial.Total:
                return primeraCuota;
            case ModalidadPagoInicial.Parcial:
                if (!importeParcial.HasValue || importeParcial.Value <= 0m)
                    throw new InvalidOperationException("Ingresá un importe de pago parcial mayor a cero.");
                if (Math.Round(importeParcial.Value, 2) != importeParcial.Value)
                    throw new InvalidOperationException("El pago parcial admite hasta dos decimales.");
                if (importeParcial.Value >= primeraCuota)
                    throw new InvalidOperationException("El pago parcial debe ser menor a la primera cuota. Para cancelarla completa, elegí Pagar la totalidad.");
                return importeParcial.Value;
            default:
                throw new InvalidOperationException("La modalidad de pago inicial no es válida.");
        }
    }
}
