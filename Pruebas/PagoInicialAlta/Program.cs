using BebesNadadores.Application.Bebes.Dtos;
using BebesNadadores.Application.Cuotas;
using BebesNadadores.Domain.Enums;

static void Igual(decimal esperado, decimal actual, string caso)
{
    if (esperado != actual)
        throw new Exception($"{caso}: esperado {esperado}; obtenido {actual}");
    Console.WriteLine($"OK: {caso}");
}
static void Rechaza(Action accion, string caso)
{
    try { accion(); }
    catch (InvalidOperationException)
    {
        Console.WriteLine($"OK: {caso}");
        return;
    }
    throw new Exception($"{caso}: se esperaba una InvalidOperationException");
}

decimal completa = ReglasPagoInicial.CalcularPrimeraCuota(140000m, false);
decimal media = ReglasPagoInicial.CalcularPrimeraCuota(140000m, true);
Igual(140000m, completa, "cuota completa");
Igual(70000m, media, "media cuota");
Igual(140000m, ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Total, null), "pago total de cuota completa");
Igual(70000m, ReglasPagoInicial.CalcularImporteCobro(media, true, ModalidadPagoInicial.Total, null), "pago total de media cuota");
Igual(40000m, ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Parcial, 40000m), "pago parcial de cuota completa");
Igual(100000m, completa - ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Parcial, 40000m), "saldo de cuota completa");
Igual(20000m, ReglasPagoInicial.CalcularImporteCobro(media, true, ModalidadPagoInicial.Parcial, 20000m), "pago parcial de media cuota");
Igual(50000m, media - ReglasPagoInicial.CalcularImporteCobro(media, true, ModalidadPagoInicial.Parcial, 20000m), "saldo de media cuota");
Igual(0m, ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Pendiente, null), "sin pago");
Igual(0m, ReglasPagoInicial.CalcularImporteCobro(media, true, ModalidadPagoInicial.Pendiente, 20000m, true), "pendiente explícito prevalece sobre datos antiguos");
Igual(70000m, ReglasPagoInicial.CalcularImporteCobro(completa, false, null, null, true), "compatibilidad anterior: cuota completa con 50%");
Igual(70000m, ReglasPagoInicial.CalcularImporteCobro(media, true, null, null, true), "compatibilidad anterior: media cuota entera");
Igual(0m, ReglasPagoInicial.CalcularImporteCobro(completa, false, null, null, false), "compatibilidad anterior: sin pago");

var descontada = ReglasCuota.CalcularImporteMensual(140000m, TipoDescuento.MontoFijo, 10000m);
Igual(65000m, ReglasPagoInicial.CalcularPrimeraCuota(descontada, true), "media cuota con descuento hermano");
Igual(65000m, ReglasPagoInicial.CalcularImporteCobro(65000m, true, ModalidadPagoInicial.Total, null), "cobro total con descuento");
Igual(50.01m, ReglasPagoInicial.CalcularPrimeraCuota(100.01m, true), "redondeo monetario");
Igual(40000.25m, ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Parcial, 40000.25m), "pago parcial con centavos");

foreach (decimal? invalido in new decimal?[] { null, 0m, -1m, 140000m, 140001m, 123.456m })
{
    Rechaza(() => ReglasPagoInicial.CalcularImporteCobro(completa, false, ModalidadPagoInicial.Parcial, invalido),
        $"parcial inválido ({invalido})");
}
Rechaza(() => ReglasPagoInicial.CalcularImporteCobro(0m, false, ModalidadPagoInicial.Total, null), "cuota de importe cero");
Rechaza(() => ReglasPagoInicial.CalcularImporteCobro(completa, false, (ModalidadPagoInicial)99, null), "modo desconocido");
var dto = new GuardarBebeDto { RegistrarPagoInicial = true, ModoPagoInicial = ModalidadPagoInicial.Pendiente };
if (dto.DebeRegistrarPagoInicial) throw new Exception("No se debe registrar un pago pendiente.");
dto.ModoPagoInicial = ModalidadPagoInicial.Total;
dto.RegistrarPagoInicial = false;
if (!dto.DebeRegistrarPagoInicial) throw new Exception("El pago total explícito debe cobrarse.");
dto.ModoPagoInicial = ModalidadPagoInicial.Parcial;
if (!dto.DebeRegistrarPagoInicial) throw new Exception("El pago parcial explícito debe cobrarse.");
dto.ModoPagoInicial = null;
if (dto.DebeRegistrarPagoInicial) throw new Exception("Sin modo y con flag anterior false no se debe cobrar.");
Console.WriteLine("OK: decisiones de caja y banco según modalidad");
